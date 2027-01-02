using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.Harness.Grok;
using Capacitor.Cli.Core.Harness.MistralVibe;
using Capacitor.Cli.Core.Mcp;
using Capacitor.Cli.Core.Toml;
using Tomlyn.Model;

namespace Capacitor.Cli.Core.Tests.Unit.Mcp;

/// <summary>What registration and uninstall do with the twelve entries kcap wrote while each toolset had a server of its
/// own, in every config format kcap writes.</summary>
public class OldMcpEntriesTests {
    [TempHome] public required TempHome Home { get; init; }

    const string Binary = "/opt/kcap/bin/kcap";

    /// <summary>One that was replaced and one whose name is still in use, each with a change of the user's.</summary>
    const string EditedGone = "kcap-memory", EditedKept = "kcap-knowledge";

    static readonly string[] Old = [.. KcapMcpToolsets.Names.Select(t => $"kcap-{t}")];
    static readonly string[] New = [.. KcapMcpServers.All.Select(s => s.Name)];

    static KcapMcpServer[] OldServers(string? driver) => [.. Old.Select(n => KcapMcpReplacements.OldRegistration(n, driver)!)];

    static readonly string[] Formats = ["cursor", "copilot", "gemini", "kiro", "opencode", "antigravity", "muse", "codex", "grok", "mistral-vibe"];

    public static IEnumerable<Func<string>> EveryFormat() => Formats.Select(f => (Func<string>)(() => f));

    static HarnessMcpProjection? Json(string format) => HarnessMcpProjections.All.SingleOrDefault(p => p.Harness == format);

    GrokPaths Grok => new(new UserHome(Home.Path), Home.Path);

    string ConfigPath => Home.PathTo("config.file");

    string PathFor(string format) => format is "grok" ? Grok.ConfigToml : ConfigPath;

    // ── the old entries, as each writer left them ───────────────────────────────────────────────

    /// <param name="edited">The entries that carry a change of the user's.</param>
    void WriteOldEntries(string format, params string[] edited) {
        if (Json(format) is { } json) {
            var marker = new McpMarker(format, Home);
            JsonMcpConfigWriter.Register(ConfigPath, OldServers(format), json.Shape, null, marker, () => Binary);
            var root  = (JsonObject)JsonNode.Parse(File.ReadAllText(ConfigPath))!;
            var block = (JsonObject)root[json.Shape.BlockKey]!;
            // The writer gives up its claim on a replaced name as soon as it has run.
            marker.Record(ConfigPath, [.. block]);
            block["mine"] = new JsonObject { ["command"] = "mine" };
            foreach (var name in edited) block[name]!["env"] = new JsonObject { ["X"] = "1" };
            File.WriteAllText(ConfigPath, root.ToJsonString());
            return;
        }

        var toml   = new StringBuilder();
        var claims = new JsonObject();

        foreach (var s in OldServers(format is "codex" ? null : format)) {
            var args    = string.Join(", ", s.Args.Select(a => $"\"{a}\""));
            var timeout = s.ToolTimeout is { } t ? (long?)t.TotalSeconds : null;

            toml.AppendLine(format is "mistral-vibe" ? "[[mcp_servers]]" : $"[mcp_servers.{s.Name}]");
            if (format is "mistral-vibe") toml.AppendLine($"name = \"{s.Name}\"\ntransport = \"stdio\"");
            toml.AppendLine($"command = \"{Binary}\"\nargs = [{args}]");
            if (timeout is not null) toml.AppendLine($"tool_timeout_sec = {timeout}");
            if (format is "codex") {
                if (s.AutoApprove) toml.AppendLine("default_tools_approval_mode = \"approve\"");
                claims[s.Name] = new JsonObject { ["fingerprint"] = CodexFingerprint(s, timeout) };
            }
            if (edited.Contains(s.Name)) toml.AppendLine("note = \"mine\"");
            if (format is "grok") toml.AppendLine($"[mcp_servers.{s.Name}.env]\nKCAP_GROK_MCP_REGISTRATION = \"{GrokMarker(s, timeout)}\"");
        }

        toml.AppendLine(format is "mistral-vibe" ? "[[mcp_servers]]\nname = \"mine\"" : "[mcp_servers.mine]").AppendLine("command = \"mine\"");
        File.WriteAllText(PathFor(format), toml.ToString());

        if (format is "codex")
            Home.CreateFile("mcp-ownership-v1.json", new JsonObject { ["version"] = 1, ["entries"] = claims }.ToJsonString());
    }

    static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    static string CodexFingerprint(KcapMcpServer s, long? timeout) {
        var args = string.Join(",", s.Args.Select(a => $$"""{"type":"string","value":"{{a}}"}"""));
        var mode = s.AutoApprove ? ""","default_tools_approval_mode":{"type":"string","value":"approve"}""" : "";
        var wait = timeout is null ? "" : $$""","tool_timeout_sec":{"type":"System.Int64","value":"{{timeout}}"}""";

        return Sha($$"""{"args":[{{args}}],"command":{"type":"string","value":"{{Binary}}"}{{mode}}{{wait}}}""").ToLowerInvariant();
    }

    static string GrokMarker(KcapMcpServer s, long? timeout) =>
        Sha($"""["{Binary}",[{string.Join(",", s.Args.Select(a => $"\"{a}\""))}],{timeout?.ToString() ?? "null"}]""");

    // ── what the code under test does to them ───────────────────────────────────────────────────

    void Register(string format, string binary = Binary) {
        switch (format) {
            case "codex":        CodexConfigToml.RegisterKcapMcpServers(ConfigPath, () => binary); break;
            case "grok":         GrokConfigToml.RegisterKcapMcpServers(Grok, () => binary); break;
            case "mistral-vibe": MistralVibeConfigToml.RegisterKcapMcpServers(ConfigPath, () => binary); break;
            default:             Json(format)!.Register(ConfigPath, Home, resolveBinaryPath: () => binary); break;
        }
    }

    void Unregister(string format) {
        switch (format) {
            case "codex":        CodexConfigToml.UnregisterKcapMcpServers(ConfigPath); break;
            case "grok":         GrokConfigToml.UnregisterKcapMcpServers(Grok); break;
            case "mistral-vibe": MistralVibeConfigToml.UnregisterKcapMcpServers(ConfigPath); break;
            default:             Json(format)!.Unregister(ConfigPath, Home); break;
        }
    }

    /// <summary>Each entry's name, and its arguments joined by spaces.</summary>
    Dictionary<string, string> Entries(string format) {
        if (Json(format) is { } json) {
            var block = (JsonObject)JsonNode.Parse(File.ReadAllText(ConfigPath))![json.Shape.BlockKey]!;
            return block.ToDictionary(e => e.Key, e => string.Join(' ',
                e.Value!["args"]?.AsArray().Select(a => (string)a!) ?? (e.Value["command"] as JsonArray)?.Skip(1).Select(a => (string)a!) ?? []));
        }

        static string Args(TomlTable t) => t.TryGetValue("args", out var a) ? string.Join(' ', ((TomlArray)a).Cast<string>()) : "";

        return TomlConfigFile.Read(PathFor(format))!["mcp_servers"] switch {
            TomlTableArray array => array.ToDictionary(t => (string)t["name"], Args),
            TomlTable table      => table.ToDictionary(e => e.Key, e => Args((TomlTable)e.Value)),
            var other            => throw new InvalidOperationException(other.GetType().Name),
        };
    }

    void Remove(string format, string name) {
        if (Json(format) is { } json) {
            var root = JsonNode.Parse(File.ReadAllText(ConfigPath))!;
            ((JsonObject)root[json.Shape.BlockKey]!).Remove(name);
            File.WriteAllText(ConfigPath, root.ToJsonString());
            return;
        }

        TomlConfigFile.Edit(PathFor(format), root => root["mcp_servers"] switch {
            TomlTableArray array => array.Remove(array.Single(t => (string)t["name"] == name)),
            TomlTable table      => table.Remove(name),
            _                    => false,
        });
    }

    string? Command(string format, string name) => (format switch {
        "codex"        => CodexConfigToml.ReadKcapServers(ConfigPath),
        "grok"         => GrokConfigToml.ReadKcapServers(Grok),
        "mistral-vibe" => MistralVibeConfigToml.ReadKcapServers(ConfigPath),
        _              => McpRegistrationAudit.ReadKcapServers(File.ReadAllText(ConfigPath), Json(format)!.Shape.BlockKey),
    }).Single(s => s.Name == name).Command;

    static string Registered(string format, string name) =>
        string.Join(' ', (format is "codex" ? KcapMcpServers.ForCodex : KcapMcpServers.ForHarness(format)).Single(s => s.Name == name).Args);

    [Test]
    [MethodDataSource(nameof(EveryFormat))]
    public async Task Twelve_entries_become_four_and_a_second_run_changes_nothing(string format) {
        WriteOldEntries(format);

        Register(format);

        var entries = Entries(format);
        await Assert.That(entries.Keys).IsEquivalentTo([.. New, "mine"]);
        foreach (var name in New) await Assert.That(entries[name]).IsEqualTo(Registered(format, name));

        var written = File.ReadAllText(PathFor(format));
        Register(format);
        await Assert.That(File.ReadAllText(PathFor(format))).IsEqualTo(written);
    }

    [Test]
    [MethodDataSource(nameof(EveryFormat))]
    public async Task An_entry_the_user_edited_stays_as_it_is(string format) {
        WriteOldEntries(format, EditedGone, EditedKept);

        foreach (var _ in (int[])[1, 2]) {
            Register(format);

            var entries = Entries(format);
            await Assert.That(entries.Keys).IsEquivalentTo([.. New, EditedGone, "mine"]);
            await Assert.That(entries[EditedGone]).IsEqualTo("mcp memory");
            await Assert.That(entries[EditedKept]).IsEqualTo("mcp knowledge");
        }

        Unregister(format);
        await Assert.That(Entries(format).Keys).IsEquivalentTo([EditedGone, EditedKept, "mine"]);
    }

    /// <summary>A tool must not be offered twice, and one the user turned off or put behind an approval must not come back
    /// without it.</summary>
    [Test]
    [MethodDataSource(nameof(EveryFormat))]
    public async Task An_edited_entrys_toolset_is_on_no_other_server_until_the_entry_is_deleted(string format) {
        WriteOldEntries(format, "kcap-plans", "kcap-pages");
        Register(format);
        var written = File.ReadAllText(PathFor(format));

        var entries = Entries(format);
        await Assert.That(entries.Keys).IsEquivalentTo([.. New, "kcap-plans", "kcap-pages", "mine"]);
        await Assert.That(entries["kcap-plans"]).IsEqualTo("mcp plans");
        await Assert.That(entries["kcap-work"]).IsEqualTo("mcp --toolsets workitems,sessions,review,handoff,analytics");
        await Assert.That(entries["kcap-sharing"]).IsEqualTo("mcp --toolsets sharing,pass");

        Register(format);
        await Assert.That(File.ReadAllText(PathFor(format))).IsEqualTo(written);

        Remove(format, "kcap-plans");
        Register(format);
        entries = Entries(format);
        await Assert.That(entries["kcap-work"]).IsEqualTo(Registered(format, "kcap-work"));
        await Assert.That(entries["kcap-sharing"]).IsEqualTo("mcp --toolsets sharing,pass");

        Unregister(format);
        await Assert.That(Entries(format).Keys).IsEquivalentTo(["kcap-pages", "mine"]);
    }

    [Test]
    [MethodDataSource(nameof(EveryFormat))]
    public async Task A_server_whose_toolsets_are_all_on_edited_entries_is_not_registered(string format) {
        string[] work = [.. KcapMcpServers.All.Single(s => s.Name == "kcap-work").Toolsets.Select(t => $"kcap-{t}")];
        WriteOldEntries(format, work);

        Register(format);

        await Assert.That(Entries(format).Keys).IsEquivalentTo([.. New.Except(["kcap-work"]), .. work, "mine"]);
    }

    /// <summary>An update moves kcap, and the entry it keeps would start a binary that is gone.</summary>
    [Test]
    [MethodDataSource(nameof(EveryFormat))]
    public async Task An_old_entry_kcap_keeps_follows_kcap_when_it_moves_and_is_still_its_own(string format) {
        WriteOldEntries(format, "kcap-knowledge");
        Register(format);

        Register(format, "/opt/moved/kcap");

        await Assert.That(Entries(format)["kcap-memory"]).IsEqualTo("mcp memory");
        await Assert.That(Command(format, "kcap-memory")).IsEqualTo("/opt/moved/kcap");

        Unregister(format);
        await Assert.That(Entries(format).Keys).IsEquivalentTo(["kcap-knowledge", "mine"]);
    }

    /// <summary>Grok's record is in the entry itself, and Mistral Vibe has none.</summary>
    [Test]
    [MethodDataSource(nameof(EveryFormat))]
    public async Task Without_the_ownership_record_no_tool_is_offered_twice(string format) {
        WriteOldEntries(format, "kcap-plans");
        if (Json(format) is not null) new McpMarker(format, Home).Clear(ConfigPath);
        if (format is "codex") File.Delete(Home.PathTo("mcp-ownership-v1.json"));

        Register(format);

        var entries = Entries(format);
        await Assert.That(entries.Keys).IsEquivalentTo((string[])(format is "codex" ? [.. Old, "mine"] : [.. New, "kcap-plans", "mine"]));
        await Assert.That(entries.Values.SelectMany(a => KcapMcpServers.ToolsetsIn(a.Split(' '))).Order()).IsEquivalentTo(KcapMcpToolsets.Names.Order());

        Unregister(format);
        await Assert.That(Entries(format).Keys).IsEquivalentTo((string[])(format is "codex" ? [.. Old, "mine"] : ["kcap-plans", "mine"]));
    }

    /// <summary>A kcap that is still there may be the user's own build, and its entry is not one kcap would write.</summary>
    [Test]
    public async Task An_unrecorded_entry_on_another_kcap_is_the_users() {
        var own = Home.CreateFile("build/kcap", "bin");
        File.WriteAllText(ConfigPath, $$"""{ "mcpServers": { "kcap-plans": { "command": {{JsonValue.Create(own).ToJsonString()}}, "args": ["mcp","plans"] } } }""");

        Register("gemini");

        await Assert.That(Entries("gemini")["kcap-plans"]).IsEqualTo("mcp plans");
        await Assert.That(Entries("gemini")["kcap-work"]).IsEqualTo("mcp --toolsets workitems,sessions,review,handoff,analytics");
    }

    /// <summary>A marker that holds only names, as older kcaps wrote it, vouches for nothing but the command.</summary>
    [Test]
    public async Task A_disabled_entry_is_the_users_under_a_marker_of_only_names() {
        var marker = new McpMarker("gemini", Home);
        File.WriteAllText(ConfigPath, """{ "mcpServers": { "kcap-plans": { "command": "kcap", "args": ["mcp","plans"], "disabled": true }, "kcap-memory": { "command": "kcap", "args": ["mcp","memory"] } } }""");
        marker.Record(ConfigPath, ["kcap-plans", "kcap-memory"]);

        Register("gemini");

        await Assert.That(Entries("gemini").Keys).IsEquivalentTo([.. New, "kcap-plans"]);
        await Assert.That(Entries("gemini")["kcap-work"]).IsEqualTo("mcp --toolsets workitems,sessions,review,handoff,analytics");
    }

    /// <summary>The user's fields stay, but not the path of a kcap that is gone: kcap has always kept this config's commands current.</summary>
    [Test]
    public async Task Mistral_Vibe_points_an_edited_entry_at_kcap_when_its_own_is_gone() {
        WriteOldEntries("mistral-vibe", "kcap-plans");

        Register("mistral-vibe", "/opt/moved/kcap");

        await Assert.That(Command("mistral-vibe", "kcap-plans")).IsEqualTo("/opt/moved/kcap");
        await Assert.That(File.ReadAllText(ConfigPath)).Contains("note = \"mine\"");
    }

    /// <summary>The edited entry still runs its one old toolset, so without the others their tools would be gone.</summary>
    [Test]
    [MethodDataSource(nameof(EveryFormat))]
    public async Task Old_entries_stay_while_an_edited_one_has_the_name_of_their_replacement(string format) {
        WriteOldEntries(format, "kcap-knowledge", "kcap-sharing");
        Register(format);
        var written = File.ReadAllText(PathFor(format));

        var entries = Entries(format);
        await Assert.That(entries.Keys).IsEquivalentTo([.. New, "kcap-memory", "kcap-pages", "kcap-pass", "mine"]);
        foreach (var toolset in (string[])["knowledge", "memory", "sharing", "pages", "pass"])
            await Assert.That(entries[$"kcap-{toolset}"]).IsEqualTo($"mcp {toolset}");

        Register(format);
        await Assert.That(File.ReadAllText(PathFor(format))).IsEqualTo(written);

        Unregister(format);
        await Assert.That(Entries(format).Keys).IsEquivalentTo(["kcap-knowledge", "kcap-sharing", "mine"]);
    }

    [Test]
    [MethodDataSource(nameof(EveryFormat))]
    public async Task Old_entries_go_once_the_edited_one_is_deleted(string format) {
        WriteOldEntries(format, "kcap-knowledge");
        Register(format);
        Remove(format, "kcap-knowledge");

        Register(format);

        await Assert.That(Entries(format).Keys).IsEquivalentTo([.. New, "mine"]);
    }

    [Test]
    [MethodDataSource(nameof(EveryFormat))]
    public async Task Uninstall_removes_old_entries_no_refresh_has_reached(string format) {
        WriteOldEntries(format);

        Unregister(format);

        await Assert.That(Entries(format).Keys).IsEquivalentTo(["mine"]);
    }

    [Test]
    [MethodDataSource(nameof(EveryFormat))]
    public async Task Uninstall_after_the_move_removes_the_four(string format) {
        WriteOldEntries(format);

        Register(format);
        Unregister(format);

        await Assert.That(Entries(format).Keys).IsEquivalentTo(["mine"]);
    }
}
