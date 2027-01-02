using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Skills;

namespace Capacitor.Cli.Core.Mcp;

/// <summary>
/// Read-modify-write engine for a harness's JSON MCP config file. Mirrors
/// <c>CodexConfigToml</c>: fail-closed on a malformed/wrong-type file (never clobber),
/// non-destructive (preserves user servers + surrounding config), idempotent, atomic.
/// Uses the JsonNode DOM — reflection-free and AOT-safe.
/// </summary>
public static class JsonMcpConfigWriter {
    static readonly Lock _writeLock = new();

    public enum Change { Unchanged, Updated, Failed }

    public static Change Register(string configPath, IReadOnlyList<KcapMcpServer> servers,
                                  McpConfigShape shape, string? cwd, IMcpMarker marker,
                                  Func<string?>? resolveBinaryPath = null) {
        var command   = KcapBinaryCommand.Resolve(resolveBinaryPath);
        var written   = new List<KeyValuePair<string, JsonNode?>>();
        var unclaimed = false;
        var gone      = new List<string>();

        var change = Update(configPath, root => {
            var changed = UseOneBlock(root, shape, out var blockKey);
            var block   = GetOrAddObject(root, blockKey); // throws on wrong-type → Failed
            written.Clear(); // Update may retry the mutate in principle — never double-record
            unclaimed = false;

            var plan = KcapMcpRegistrationPlan.For(servers, EntriesOf(block));

            foreach (var name in plan.Removed) changed |= block.Remove(name);

            foreach (var s in plan.Servers) {
                var rendered = RenderEntry(s, shape, cwd, command);
                written.Add(new(s.Name, rendered));
                if (block[s.Name] is { } existing) unclaimed |= !marker.Owns(configPath, s.Name, existing);
                if (JsonNode.DeepEquals(block[s.Name], rendered)) continue;
                block[s.Name] = rendered;
                changed = true;
            }

            gone = [.. KcapMcpRegistrationPlan.Names.Where(n => block[n] is null || KcapMcpReplacements.ByOldName.ContainsKey(n)).Except(plan.Servers.Select(s => s.Name))];
            return changed;
        });

        IReadOnlyList<KcapMcpEntry> EntriesOf(JsonObject block) => [
            .. KcapMcpRegistrationPlan.Names.Union(servers.Select(s => s.Name)).Where(n => block[n] is not null)
                .Select(n => new KcapMcpEntry(n, ArgsOf(block[n]!, shape), OwnerOf(n, block[n]!)))];

        KcapMcpEntry.Writer OwnerOf(string name, JsonNode entry) =>
            marker.Owns(configPath, name, entry) ? KcapMcpEntry.Writer.Kcap
            : ((KcapMcpServer?[])[servers.FirstOrDefault(s => s.Name == name), KcapMcpReplacements.OldRegistration(name)])
                .Any(s => s is not null && IsKcapRegistration(entry, RenderEntry(s, shape, cwd, command), shape, command)) ? KcapMcpEntry.Writer.LooksLikeKcap
            : KcapMcpEntry.Writer.User;

        // Record ownership only AFTER the config write commits (config first, claim second —
        // the CodexConfigToml crash ordering): a crash between the two leaks an unowned entry,
        // which registration and uninstall deliberately preserve, whereas the reverse order
        // could claim (fingerprint) a shape that never reached disk and strand healing.
        // Adoption records even on an Unchanged config (that IS the marker-only repair).
        if ((change == Change.Updated || (change == Change.Unchanged && unclaimed)) && written.Count > 0) {
            // A marker failure must never fail the caller: the config — the user-visible
            // artifact — already committed, and setup/plugin install must not report a
            // registration that IS in place as a hard failure (never-fails-install contract).
            // Degraded ownership self-heals: the committed entries still match the canonical
            // shape, so the next register/refresh pass takes them for kcap's and re-records it.
            try { marker.Record(configPath, written); }
            catch { /* degraded: ownership heals on the next pass */ }
        }

        // A claim on an entry that is gone would only let a later hand-added one under that name read as kcap's and be
        // deleted. One the user changed keeps its claim where kcap still uses the name, so undoing the change returns it.
        if (change != Change.Failed) {
            try { marker.Forget(configPath, gone); }
            catch { /* best-effort, like Record */ }
        }
        return change;
    }

    public static Change Unregister(string configPath, McpConfigShape shape, IMcpMarker marker) {
        var change = Update(configPath, root => {
            var changed = UseOneBlock(root, shape, out var blockKey);
            if (root[blockKey] is not JsonObject block) return changed;

            foreach (var name in marker.Owned(configPath).ToArray()) {
                if (block[name] is { } entry && marker.Owns(configPath, name, entry) && block.Remove(name))
                    changed = true;
            }

            if (block.Count == 0 && root.Remove(blockKey)) changed = true;
            return changed;
        });

        // Always clear kcap's ownership marker on unregister — even when there were no JSON entries
        // to remove (e.g. the user hand-deleted them) — so no orphaned marker is left. Skip only on a
        // hard failure (couldn't read/parse the config) so state stays recoverable.
        if (change != Change.Failed) marker.Clear(configPath);
        return change;
    }

    /// <summary>Whether <paramref name="existing"/> differs from <paramref name="rendered"/> only by a kcap
    /// command and by the args, which <see cref="KcapMcpRegistrationPlan"/> looks at. The keys must be exactly those this
    /// shape writes, every other one with the value it writes, so a disabled server, an added env or a
    /// pinned cwd stays, and so does a removed <c>trust</c> or <c>cwd</c>.</summary>
    static bool IsKcapRegistration(JsonNode existing, JsonObject rendered, McpConfigShape shape, string kcap) {
        if (existing is not JsonObject entry) return false;
        if (rendered.Any(field => !entry.ContainsKey(field.Key))) return false;

        foreach (var (key, value) in entry) {
            if (!rendered.ContainsKey(key)) return false;

            var matches = key switch {
                "command" => IsKcapCommand(shape.CommandAsArgvArray ? (value as JsonArray)?.FirstOrDefault() : value, kcap),
                "args" when !shape.CommandAsArgvArray => value is JsonArray,
                _ => JsonNode.DeepEquals(value, rendered[key]),
            };
            if (!matches) return false;
        }

        return true;
    }

    /// <summary>A kcap command kcap may take over: the bare <c>kcap</c>, the one it writes now, or an absolute one whose
    /// binary is gone. Any other kcap binary that is still there may be the user's own build.</summary>
    static bool IsKcapCommand(JsonNode? node, string kcap) =>
        node is JsonValue v && v.TryGetValue<string>(out var command)
     && (command == kcap || KcapBinaryCommand.IsKcap(command) && (command == KcapMcpServers.Command || !File.Exists(command)));

    /// <summary>What an entry starts its command with. An argument that is no string can be none of kcap's, and reads as empty.</summary>
    static IReadOnlyList<string> ArgsOf(JsonNode entry, McpConfigShape shape) {
        if (entry is not JsonObject o) return [];

        var args = (shape.CommandAsArgvArray ? (o["command"] as JsonArray)?.Skip(1) : o["args"] as JsonArray) ?? [];

        return [.. args.Select(a => a is JsonValue v && v.TryGetValue<string>(out var text) ? text : "")];
    }

    static JsonObject RenderEntry(KcapMcpServer s, McpConfigShape shape, string? cwd, string command) {
        var o = new JsonObject();
        if (shape.TypeValue is not null) o["type"] = shape.TypeValue;
        if (shape.TransportValue is not null) o["transport"] = shape.TransportValue;

        if (shape.CommandAsArgvArray) {
            // Use the implicit string -> JsonValue conversion (cast to JsonNode?) rather
            // than JsonValue.Create / collection expressions, which lower to generic
            // Add<T> and trip NativeAOT (IL3050). Matches ReviewLaunchBuilder's pattern.
            var argv = new JsonArray();
            argv.Add((JsonNode?)command);
            foreach (var a in s.Args) argv.Add((JsonNode?)a);
            o["command"] = argv;
        } else {
            o["command"] = command;
            var args = new JsonArray();
            foreach (var a in s.Args) args.Add((JsonNode?)a);
            o["args"] = args;
        }

        if (cwd is not null && s.NeedsProjectCwd) o["cwd"] = cwd;
        if (shape.Enable == EnableStyle.EnabledTrue) o["enabled"] = true;
        if (shape.ModeValue is not null) o["mode"] = shape.ModeValue;

        // Only where the harness has a per-server trust knob; flows, memory and pages keep prompting.
        if (s.AutoApprove && shape.Trust == TrustStyle.TrustBool) o["trust"] = true;   // Gemini

        return o;
    }

    static Change Update(string configPath, Func<JsonObject, bool> mutate) {
        lock (_writeLock) {
            JsonObject root;
            var        style = JsonFileStyle.New;

            if (File.Exists(configPath)) {
                try {
                    (var text, style) = JsonFileStyle.Read(configPath);
                    // An empty or whitespace-only file has nothing to preserve, so treat it as an
                    // empty config rather than fail-closed malformed JSON — some harnesses (e.g.
                    // Antigravity) ship a 0-byte mcp_config.json on first run.
                    if (string.IsNullOrWhiteSpace(text)) {
                        root = new JsonObject();
                    } else {
                        var parsed = JsonNode.Parse(text);
                        if (parsed is not JsonObject obj) return Change.Failed; // wrong top-level type
                        root = obj;
                    }
                } catch {
                    return Change.Failed; // malformed — never clobber
                }
            } else {
                root = new JsonObject();
            }

            bool changed;
            try { changed = mutate(root); }
            catch { return Change.Failed; } // e.g. wrong-type block

            if (!changed) return Change.Unchanged;

            try {
                var dir = Path.GetDirectoryName(configPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                AtomicFile.Replace(configPath, style.Serialize(root));
                return Change.Updated;
            } catch { return Change.Failed; }
        }
    }

    /// <summary>Picks the block kcap's servers go in: the alternate spelling when the file has only that,
    /// otherwise the shape's own. A file with both has the alternate's entries folded into the shape's
    /// own block, and is refused untouched when the two define one name differently; returns whether the
    /// fold changed the file.</summary>
    static bool UseOneBlock(JsonObject root, McpConfigShape shape, out string blockKey) {
        blockKey = shape.BlockKey;
        if (shape.AlternateBlockKey is not { } alternate || !root.ContainsKey(alternate)) return false;
        if (!root.ContainsKey(shape.BlockKey)) {
            blockKey = alternate;
            return false;
        }

        if (root[alternate] is not JsonObject from || root[shape.BlockKey] is not JsonObject into)
            throw new InvalidOperationException($"`{shape.BlockKey}` and `{alternate}` are both present and one is not an object.");

        if (from.FirstOrDefault(kv => into.TryGetPropertyValue(kv.Key, out var kept) && !JsonNode.DeepEquals(kept, kv.Value)).Key is { } clash)
            throw new InvalidOperationException($"`{shape.BlockKey}` and `{alternate}` both define `{clash}`, differently.");

        foreach (var (name, entry) in from.ToArray()) {
            from.Remove(name);
            into.TryAdd(name, entry);
        }
        root.Remove(alternate);
        return true;
    }

    static JsonObject GetOrAddObject(JsonObject parent, string key) {
        if (parent.TryGetPropertyValue(key, out var v)) {
            if (v is JsonObject obj) return obj;
            throw new InvalidOperationException($"`{key}` is present but not an object; refusing to overwrite.");
        }
        var created = new JsonObject();
        parent[key] = created;
        return created;
    }
}
