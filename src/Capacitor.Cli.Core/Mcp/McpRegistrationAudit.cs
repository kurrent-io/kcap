using System.Text.Json;
using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Mcp;

public enum McpRegistrationIssue {
    /// <summary>The entry is semantically the canonical kcap registration (recognized kcap
    /// command, exact canonical args, no customization), so a plugin-shipped entry fully
    /// shadows it and it is safe to remove.</summary>
    CanonicalDuplicate,

    /// <summary>The entry is exactly what kcap registered under this name while each toolset had a server of
    /// its own. The plugin's servers have those tools, so it is safe to remove.</summary>
    OldRegistration,

    /// <summary>Same name as a kcap server but structurally divergent (custom command, args,
    /// env, or extra fields). Reported so the user can decide; never removed — same name does
    /// not imply ownership.</summary>
    Conflict
}

/// <param name="Scope"><c>user</c> for the top-level <c>mcpServers</c> block, or
/// <c>projects[&lt;path&gt;]</c> for a per-project block.</param>
public sealed record McpRegistrationFinding(string Scope, string Name, McpRegistrationIssue Issue);

/// <summary>
/// Pure audit over Claude Code's user config (<c>~/.claude.json</c>) content: finds user- and
/// project-scope MCP registrations that duplicate the kcap Claude plugin's shipped servers.
/// Each duplicate costs one extra resident server process per open Claude session.
///
/// Classification is STRUCTURAL, never name-only: an entry is a removable duplicate only when
/// it is semantically canonical (a recognized kcap command, the exact args kcap registers or used to
/// register for that name, and no custom env/extra fields). A divergent same-name
/// entry is reported as a <see cref="McpRegistrationIssue.Conflict"/> and preserved — this
/// repo's standing policy is that same name does not imply ownership (see
/// <c>JsonMcpConfigWriter</c> / <c>CodexConfigToml</c>).
///
/// Callers own the "is the kcap Claude plugin actually present?" gate
/// (<c>ClaudePluginInstaller.IsInstalled</c>) — without the plugin nothing is shadowed and
/// nothing here is a duplicate.
/// </summary>
public static class McpRegistrationAudit {
    public const string UserScope = "user";

    /// <summary>
    /// Finds kcap-named MCP entries in both Claude config scopes: the top-level
    /// <c>mcpServers</c> block and every <c>projects[&lt;path&gt;].mcpServers</c> block (the
    /// latter is what <c>ClaudeLauncher.WriteMcpConfig</c> copies into agent worktrees).
    /// Unreadable/misshapen JSON yields no findings — the audit is diagnostics, never a gate.
    /// </summary>
    public static IReadOnlyList<McpRegistrationFinding> FindClaudeDuplicates(
        string claudeUserConfigJson, string? nativeBinaryPath = null) {
        var findings = new List<McpRegistrationFinding>();

        try {
            if (JsonNode.Parse(claudeUserConfigJson) is not JsonObject root) return findings;

            Collect(root["mcpServers"] as JsonObject, UserScope, nativeBinaryPath, projectPath: null, findings);

            if (root["projects"] is JsonObject projects)
                foreach (var (key, project) in projects) {
                    Collect((project as JsonObject)?["mcpServers"] as JsonObject,
                            $"projects[{key}]", nativeBinaryPath, projectPath: key, findings);
                }
        } catch {
            // Unreadable config — nothing to report.
        }

        return findings;
    }

    /// <summary>
    /// Returns the config with every <see cref="McpRegistrationIssue.CanonicalDuplicate"/> and
    /// <see cref="McpRegistrationIssue.OldRegistration"/> entry removed from both scopes; conflicts and everything else are preserved verbatim.
    /// Returns the input unchanged when it cannot be parsed (never clobber).
    /// </summary>
    public static string RemoveClaudeDuplicates(string claudeUserConfigJson, string? nativeBinaryPath = null) {
        try {
            if (JsonNode.Parse(claudeUserConfigJson) is not JsonObject root) return claudeUserConfigJson;

            RemoveCanonical(root["mcpServers"] as JsonObject, nativeBinaryPath, projectPath: null);

            if (root["projects"] is JsonObject projects)
                foreach (var (key, project) in projects) {
                    RemoveCanonical((project as JsonObject)?["mcpServers"] as JsonObject, nativeBinaryPath,
                                    projectPath: key);
                }

            return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        } catch {
            return claudeUserConfigJson;
        }
    }

    /// <summary>The <c>cwd</c> value the shipped Claude plugin uses for repo-scoped servers —
    /// Claude expands it to the project dir, so it never customizes execution context.</summary>
    public const string ClaudeProjectDirPlaceholder = "${CLAUDE_PROJECT_DIR}";

    /// <summary>
    /// True when <paramref name="entry"/> is semantically the canonical registration of the
    /// kcap server named <paramref name="name"/>, today's or the old one: a recognized kcap command (the literal
    /// <c>kcap</c>, or exactly <paramref name="nativeBinaryPath"/> when provided), the exact
    /// canonical args, or those for some of its toolsets, and only cosmetic extra fields (<c>type: "stdio"</c>,
    /// <c>description</c>, an EMPTY <c>env</c>). Anything else — including a same-named entry
    /// pointing at a different binary — is not canonical and must be preserved.
    ///
    /// <para><c>cwd</c> is NOT cosmetic — it changes the server's execution context (repo
    /// scoping), so an arbitrary value is a customization. It is canonical only on a server
    /// that requires a project cwd (<see cref="KcapMcpServer.NeedsProjectCwd"/>) and only when
    /// it is the shipped <see cref="ClaudeProjectDirPlaceholder"/>, or — for a project-scoped
    /// entry — exactly the project's own path (<paramref name="projectPath"/>), which is what
    /// the placeholder would expand to anyway.</para>
    /// </summary>
    public static bool IsCanonicalKcapEntry(string? name, JsonNode? entry, string? nativeBinaryPath,
                                            string? projectPath = null) =>
        name is not null && entry is JsonObject obj
     && (Registers(obj, Current(name), nativeBinaryPath, projectPath)
      || Registers(obj, KcapMcpReplacements.OldRegistration(name), nativeBinaryPath, projectPath));

    static bool Registers(JsonObject obj, KcapMcpServer? descriptor, string? nativeBinaryPath, string? projectPath) {
        if (descriptor is null) return false;

        if (!IsRecognizedKcapCommand(StringValue(obj["command"]), nativeBinaryPath)) return false;

        if (obj["args"] is not JsonArray args || !descriptor.IsStartedBy([.. args.Select(a => StringValue(a) ?? "")])) return false;

        foreach (var (key, value) in obj) {
            switch (key) {
                case "command" or "args":
                    break;
                case "type":
                    if (!string.Equals(StringValue(value), "stdio", StringComparison.Ordinal)) return false;
                    break;
                case "cwd":
                    if (!descriptor.NeedsProjectCwd) return false; // this server takes no cwd → customization
                    var cwd = StringValue(value);
                    if (cwd is null) return false;
                    if (!string.Equals(cwd, ClaudeProjectDirPlaceholder, StringComparison.Ordinal) &&
                        !(projectPath is not null && string.Equals(cwd, projectPath, StringComparison.Ordinal)))
                        return false; // any other cwd redirects execution context → preserved
                    break;
                case "description":
                    if (StringValue(value) is null) return false;
                    break;
                case "env":
                    if (value is not JsonObject { Count: 0 }) return false;
                    break;
                default:
                    return false; // custom field → not canonical
            }
        }

        return true;
    }

    /// <summary>The entries under <paramref name="blockKey"/> that have a command. Empty for a config that cannot be read.</summary>
    public static IReadOnlyList<ConfiguredKcapServer> ReadKcapServers(string configJson, string blockKey = "mcpServers") {
        try {
            return JsonNode.Parse(configJson) is JsonObject root && root[blockKey] is JsonObject block
                ? [.. block.Where(e => IsKcapName(e.Key)).Select(e => (e.Key, Entry: e.Value as JsonObject)).Where(e => e.Entry is not null)
                    .Select(e => new ConfiguredKcapServer(e.Key, CommandLine(e.Entry!), !IsFlag(e.Entry!["disabled"], true) && !IsFlag(e.Entry["enabled"], false)))
                    .Where(e => e.CommandLine.Count > 0)]
                : [];
        } catch {
            return [];
        }

        static bool IsFlag(JsonNode? node, bool flag) => node is JsonValue v && v.TryGetValue<bool>(out var given) && given == flag;
    }

    /// <summary>The command and its arguments, which OpenCode keeps in one array. Empty without a command; what is no
    /// string reads as an empty argument.</summary>
    static string[] CommandLine(JsonObject entry) =>
        entry["command"] is JsonArray whole ? [.. whole.Select(a => StringValue(a) ?? "")]
        : StringValue(entry["command"]) is { } command ? [command, .. (entry["args"] as JsonArray ?? []).Select(a => StringValue(a) ?? "")]
        : [];

    /// <summary>Whether kcap registers a server under this name, or did.</summary>
    public static bool IsKcapName(string name) => Current(name) is not null || KcapMcpReplacements.ByOldName.ContainsKey(name);

    /// <summary>The literal <c>kcap</c> (PATH/wrapper resolution) or, when the caller can
    /// resolve it, exactly the current native binary path. Deliberately NOT any path whose
    /// basename happens to be <c>kcap</c> — a user pointing a same-named entry at a custom
    /// build is a conflict to preserve, not a duplicate to remove.</summary>
    static bool IsRecognizedKcapCommand(string? command, string? nativeBinaryPath) =>
        command is not null &&
        (string.Equals(command, KcapMcpServers.Command, StringComparison.Ordinal) ||
         (nativeBinaryPath is not null && string.Equals(command, nativeBinaryPath, StringComparison.Ordinal)));

    public static bool IsAbsoluteKcapBinaryPath(string command) {
        if (!Path.IsPathRooted(command)) return false;
        var baseName = Path.GetFileNameWithoutExtension(command);
        return string.Equals(baseName, "kcap", StringComparison.OrdinalIgnoreCase);
    }

    static void Collect(JsonObject? block, string scope, string? nativeBinaryPath, string? projectPath,
                        List<McpRegistrationFinding> findings) {
        if (block is null) return;

        foreach (var (name, entry) in block) {
            if (!IsKcapName(name)) continue;

            findings.Add(new McpRegistrationFinding(
                scope, name,
                !IsCanonicalKcapEntry(name, entry, nativeBinaryPath, projectPath)           ? McpRegistrationIssue.Conflict
                : Registers((JsonObject)entry!, Current(name), nativeBinaryPath, projectPath) ? McpRegistrationIssue.CanonicalDuplicate
                                                                                              : McpRegistrationIssue.OldRegistration));
        }
    }

    static void RemoveCanonical(JsonObject? block, string? nativeBinaryPath, string? projectPath) {
        if (block is null) return;

        foreach (var name in block
                     .Where(kv => IsCanonicalKcapEntry(kv.Key, kv.Value, nativeBinaryPath, projectPath))
                     .Select(kv => kv.Key)
                     .ToArray())
            block.Remove(name);
    }

    static KcapMcpServer? Current(string name) =>
        KcapMcpServers.All.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    static string? StringValue(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue(out string? s) ? s : null;
}
