using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.Harness.Grok;
using Capacitor.Cli.Core.Harness.MistralVibe;
using Capacitor.Cli.Core.Harness.Muse;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>
/// The MCP-registrations doctor section, run entirely against fixture files in temp dirs
/// (never the real ~/.claude.json or harness configs). Pins: the plugin-installed gate, the
/// structural duplicate-vs-conflict split, --clean removing only canonical duplicates, and
/// the two-tier stale-path scan (missing binary vs. differs-from-current-resolution).
/// </summary>
public class McpDoctorSectionTests {
    /// <summary>Owns the scratch directory the fixture files live in, so `using` at each call site
    /// reaps it — nothing deleted these before.</summary>
    sealed record Fixture(TempDir Tmp) : IDisposable {
        public string Dir            => Tmp.Path;
        public string ClaudeConfig   => Tmp.PathTo(".claude.json");
        public string ClaudeSettings => Tmp.PathTo("settings.json");

        public static Fixture Create() => new(new TempDir());

        public void Dispose() => Tmp.Dispose();

        /// <summary>An EFFECTIVE plugin install: enabled registration + the plugin's INSTALLED
        /// payload (installed_plugins.json → installPath cache dir shipping .mcp.json) — what
        /// the destructive duplicate audit requires.</summary>
        public void InstallPlugin() {
            var installPath = Path.Combine(Dir, "plugins", "cache", "kcap", "kcap", "1.0.0");
            Directory.CreateDirectory(installPath);
            File.WriteAllText(Path.Combine(installPath, ".mcp.json"), "{}");
            File.WriteAllText(Path.Combine(Dir, "plugins", "installed_plugins.json"), $$"""
                { "version": 2, "plugins": { "kcap@kcap": [
                    { "scope": "user", "installPath": {{JsonValue.Create(installPath).ToJsonString()}}, "version": "1.0.0" } ] } }
                """);
            File.WriteAllText(ClaudeSettings, """{ "enabledPlugins": { "kcap@kcap": true } }""");
        }

        /// <summary>The refresh gate's weakest signal: a version marker with no enabled
        /// registration and no payload — must never authorize the duplicate audit.</summary>
        public void WriteStaleMarkerOnly() =>
            File.WriteAllText(Path.Combine(Dir, ".kcap-plugin-version"), "9.9.9");
    }

    static async Task<(int Issues, string Output)> RunAsync(Fixture f, bool clean = false,
            IReadOnlyList<McpDoctorSection.RegistrationFile>? files = null,
            string? codexConfigPath = null, string? nativeBinaryPath = null) {
        await using var writer = new StringWriter();
        IReadOnlyList<McpDoctorSection.RegistrationFile> codex =
            codexConfigPath is null ? [] : [new("Codex", codexConfigPath, CodexConfigToml.ReadKcapServers)];
        var issues = await McpDoctorSection.RunAsync(writer, clean, f.ClaudeConfig, f.ClaudeSettings, [.. files ?? [], .. codex], nativeBinaryPath);
        return (issues, writer.ToString());
    }

    const string DuplicateAndConflictConfig = """
        { "mcpServers": {
            "kcap-flows":    { "command": "kcap", "args": ["mcp","--toolsets","flows"] },
            "kcap-sessions": { "command": "kcap", "args": ["mcp","sessions"], "env": { "X": "1" } },
            "other":         { "command": "npx" } },
          "projects": { "/w/repo": { "mcpServers": {
            "kcap-review": { "command": "kcap", "args": ["mcp","review"] } } } } }
        """;

    [Test]
    public async Task Reports_duplicates_in_both_scopes_and_conflicts_without_mutating() {
        using var f = Fixture.Create();
        f.InstallPlugin();
        File.WriteAllText(f.ClaudeConfig, DuplicateAndConflictConfig);

        var (issues, output) = await RunAsync(f);

        await Assert.That(issues).IsEqualTo(3);
        await Assert.That(output).Contains("duplicate MCP registration 'kcap-flows' (user)");
        await Assert.That(output).Contains("outdated MCP registration 'kcap-review' (projects[/w/repo])");
        await Assert.That(output).Contains("it still works, but the kcap plugin has the same tools on 'kcap-work'");
        await Assert.That(output).Contains("same-named MCP registration 'kcap-sessions'");
        // Read-only by default (passive doctor must not mutate).
        await Assert.That(File.ReadAllText(f.ClaudeConfig)).IsEqualTo(DuplicateAndConflictConfig);
    }

    [Test]
    public async Task Clean_removes_only_canonical_duplicates_and_preserves_conflicts() {
        using var f = Fixture.Create();
        f.InstallPlugin();
        File.WriteAllText(f.ClaudeConfig, DuplicateAndConflictConfig);

        var (_, output) = await RunAsync(f, clean: true);

        await Assert.That(output).Contains("removed 2 duplicate MCP registration(s)");
        var root = (JsonObject)JsonNode.Parse(File.ReadAllText(f.ClaudeConfig))!;
        var servers = (JsonObject)root["mcpServers"]!;
        await Assert.That(servers.ContainsKey("kcap-flows")).IsFalse();     // canonical → removed
        await Assert.That(servers.ContainsKey("kcap-sessions")).IsTrue();   // conflict → preserved
        await Assert.That(servers.ContainsKey("other")).IsTrue();           // foreign → preserved
        var project = (JsonObject)root["projects"]!["/w/repo"]!["mcpServers"]!;
        await Assert.That(project.ContainsKey("kcap-review")).IsFalse();    // project scope cleaned too
    }

    [Test]
    public async Task Without_the_plugin_installed_nothing_is_flagged_or_removed() {
        using var f = Fixture.Create(); // no settings.json → plugin not installed
        File.WriteAllText(f.ClaudeConfig, DuplicateAndConflictConfig);

        var (issues, output) = await RunAsync(f, clean: true);

        await Assert.That(issues).IsEqualTo(0);
        await Assert.That(output).Contains("no issues found");
        await Assert.That(File.ReadAllText(f.ClaudeConfig)).IsEqualTo(DuplicateAndConflictConfig);
    }

    [Test]
    public async Task Stale_version_marker_alone_never_authorizes_flagging_or_cleanup() {
        using var f = Fixture.Create();
        f.WriteStaleMarkerOnly(); // satisfies the refresh gate (IsInstalled) but is not effective
        File.WriteAllText(f.ClaudeConfig, DuplicateAndConflictConfig);

        var (issues, output) = await RunAsync(f, clean: true);

        await Assert.That(issues).IsEqualTo(0);
        await Assert.That(output).Contains("no issues found");
        await Assert.That(File.ReadAllText(f.ClaudeConfig)).IsEqualTo(DuplicateAndConflictConfig);
    }

    [Test]
    public async Task Enabled_registration_without_a_resolvable_payload_never_authorizes_cleanup() {
        using var f = Fixture.Create();
        f.InstallPlugin();
        Directory.Delete(Path.Combine(f.Dir, "plugins", "cache"), recursive: true); // re-layout: installed payload gone
        File.WriteAllText(f.ClaudeConfig, DuplicateAndConflictConfig);

        var (issues, _) = await RunAsync(f, clean: true);

        await Assert.That(issues).IsEqualTo(0);
        await Assert.That(File.ReadAllText(f.ClaudeConfig)).IsEqualTo(DuplicateAndConflictConfig);
    }

    [Test]
    public async Task Missing_claude_config_reports_healthy() {
        using var f = Fixture.Create();
        var (issues, output) = await RunAsync(f);
        await Assert.That(issues).IsEqualTo(0);
        await Assert.That(output).Contains("no issues found");
    }

    [Test]
    public async Task Stale_scan_distinguishes_missing_binary_from_outdated_resolution() {
        using var f = Fixture.Create();
        var current = Path.Combine(f.Dir, "kcap");     // exists = the "current" binary
        var old     = Path.Combine(f.Dir, "old", "kcap"); // exists but differs from current
        File.WriteAllText(current, "bin");
        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
        File.WriteAllText(old, "bin");
        var missing = Path.Combine(f.Dir, "gone", "kcap"); // never created

        var cursor = Path.Combine(f.Dir, "cursor-mcp.json");
        File.WriteAllText(cursor, $$"""
            { "mcpServers": {
                "kcap-knowledge": { "command": {{JsonValue.Create(missing).ToJsonString()}}, "args": ["mcp","--toolsets","memory,knowledge"] },
                "kcap-work":      { "command": {{JsonValue.Create(old).ToJsonString()}}, "args": ["mcp","--toolsets","workitems,plans,sessions,review,handoff,analytics"] },
                "kcap-flows":     { "command": {{JsonValue.Create(current).ToJsonString()}}, "args": ["mcp","--toolsets","flows"] },
                "my-tool":        { "command": "/does/not/exist/anywhere" } } }
            """);

        var (issues, output) = await RunAsync(f,
            files: [new McpDoctorSection.RegistrationFile("Cursor", cursor, "mcpServers")],
            nativeBinaryPath: current);

        await Assert.That(issues).IsEqualTo(2);
        await Assert.That(output).Contains("stale MCP registration 'kcap-knowledge'");  // missing file
        await Assert.That(output).Contains("re-run `kcap setup`");
        await Assert.That(output).Contains("outdated MCP registration 'kcap-work'");     // differs from current
        await Assert.That(output).DoesNotContain("kcap-flows");                          // current → healthy
        await Assert.That(output).DoesNotContain("my-tool");                             // non-kcap → never inspected
    }

    /// <summary>
    /// The clean commits under a lock and re-reads first: a concurrent write to ~/.claude.json
    /// (Claude itself, the daemon's trust write) between the snapshot and the commit must abort
    /// the clean rather than be silently overwritten by a rewrite of the stale snapshot.
    /// </summary>
    [Test]
    public async Task Clean_aborts_without_writing_when_the_config_changed_after_the_snapshot() {
        using var f = Fixture.Create();
        File.WriteAllText(f.ClaudeConfig, DuplicateAndConflictConfig);
        var snapshot = DuplicateAndConflictConfig;

        // Another writer lands between the findings snapshot and the commit.
        const string concurrent = """{ "mcpServers": { "kcap-flows": { "command": "kcap", "args": ["mcp","flows"] } }, "newTrust": true }""";
        File.WriteAllText(f.ClaudeConfig, concurrent);

        var outcome = McpDoctorSection.TryCleanClaudeConfig(f.ClaudeConfig, snapshot, null, out _);

        await Assert.That(outcome).IsEqualTo(McpDoctorSection.CleanOutcome.Conflicted);
        await Assert.That(File.ReadAllText(f.ClaudeConfig)).IsEqualTo(concurrent); // the other writer's update survives
    }

    [Test]
    public async Task Clean_commits_when_the_snapshot_is_still_current() {
        using var f = Fixture.Create();
        File.WriteAllText(f.ClaudeConfig, DuplicateAndConflictConfig);

        var outcome = McpDoctorSection.TryCleanClaudeConfig(f.ClaudeConfig, DuplicateAndConflictConfig, null, out _);

        await Assert.That(outcome).IsEqualTo(McpDoctorSection.CleanOutcome.Cleaned);
        var servers = (JsonObject)JsonNode.Parse(File.ReadAllText(f.ClaudeConfig))!["mcpServers"]!;
        await Assert.That(servers.ContainsKey("kcap-flows")).IsFalse();
        // No temp litter left beside the config.
        await Assert.That(Directory.GetFiles(f.Dir, ".claude.json.tmp-*")).IsEmpty();
    }

    /// <summary>A 0600 config must not come back 0644: the rewrite preserves the target's mode.</summary>
    [Test]
    public async Task Clean_preserves_the_configs_unix_mode() {
        if (OperatingSystem.IsWindows()) return;
        using var f = Fixture.Create();
        File.WriteAllText(f.ClaudeConfig, DuplicateAndConflictConfig);
        File.SetUnixFileMode(f.ClaudeConfig, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var outcome = McpDoctorSection.TryCleanClaudeConfig(f.ClaudeConfig, DuplicateAndConflictConfig, null, out _);

        await Assert.That(outcome).IsEqualTo(McpDoctorSection.CleanOutcome.Cleaned);
        await Assert.That(File.GetUnixFileMode(f.ClaudeConfig))
            .IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>A refresh leaves an entry the user edited, which then goes on starting an old command beside the new servers.</summary>
    [Test]
    public async Task An_entry_still_on_an_old_command_is_reported_with_what_replaces_it() {
        using var f = Fixture.Create();
        var cursor = f.Tmp.CreateFile("cursor-mcp.json", """
            { "mcpServers": {
                "kcap-plans":   { "command": "kcap", "args": ["mcp","plans"], "env": { "A": "1" } },
                "kcap-sharing": { "command": "kcap", "args": ["mcp","--toolsets","pages,sharing,pass"] } } }
            """);
        var codex = f.Tmp.CreateFile("config.toml", """
            [mcp_servers.kcap-pages]
            command = "kcap"
            args = ["mcp", "pages"]
            """);

        var (issues, output) = await RunAsync(f, files: [new("Cursor", cursor, "mcpServers")], codexConfigPath: codex);

        await Assert.That(issues).IsEqualTo(2);
        await Assert.That(output).Contains($"outdated MCP registration 'kcap-plans' (Cursor) in {cursor}: it still works, and its tools are not on today's 'kcap-work' server while it is there.");
        await Assert.That(output).Contains($"outdated MCP registration 'kcap-pages' (Codex) in {codex}: it still works, and its tools are not on today's 'kcap-sharing' server while it is there.");
    }

    /// <summary>No setup heals the path of an entry the user changed, and one that is off or has no binary does not work.</summary>
    [Test]
    public async Task An_old_command_is_reported_as_one_whatever_state_its_entry_is_in() {
        using var f = Fixture.Create();
        var current = f.Tmp.CreateFile("kcap", "bin");
        var other   = f.Tmp.CreateFile("old/kcap", "bin");
        var missing = f.Tmp.PathTo("gone/kcap");
        var gemini  = f.Tmp.CreateFile("gemini.json", new JsonObject { ["mcpServers"] = new JsonObject {
            ["kcap-plans"]  = Entry(other, "plans"),
            ["kcap-memory"] = Entry(missing, "memory"),
            ["kcap-pages"]  = Entry(current, "pages", disabled: true),
        } }.ToJsonString());

        var (issues, output) = await RunAsync(f, files: [new("Gemini", gemini, "mcpServers")], nativeBinaryPath: current);

        await Assert.That(issues).IsEqualTo(3);
        await Assert.That(output).Contains($"'kcap-plans' (Gemini) in {gemini}: it still works,");
        await Assert.That(output).Contains($"'kcap-memory' (Gemini) in {gemini}: {missing} no longer exists,");
        await Assert.That(output).Contains($"'kcap-pages' (Gemini) in {gemini}: it is turned off,");
        await Assert.That(output).DoesNotContain("healed by");
        await Assert.That(output).DoesNotContain("re-run");

        static JsonObject Entry(string command, string toolset, bool disabled = false) {
            var entry = new JsonObject { ["command"] = command, ["args"] = new JsonArray("mcp", toolset) };
            if (disabled) entry["disabled"] = true;
            return entry;
        }
    }

    [Test]
    public async Task Every_agent_kcap_writes_servers_for_is_covered() {
        using var f    = Fixture.Create();
        using var home = new TempHome();
        var harnesses  = TestHarnesses.Under(home);
        var toml       = "[mcp_servers.kcap-plans]\ncommand = \"kcap\"\nargs = [\"mcp\", \"plans\"]\n";
        Write(harnesses.Of<GrokHarness>().Paths.ConfigToml, "disabled_mcp_servers = [\"kcap-memory\"]\n" + toml + toml.Replace("kcap-plans", "kcap-memory"));
        Write(harnesses.Of<MistralVibeHarness>().Paths.ConfigToml, toml.Replace("[mcp_servers.kcap-plans]", "[[mcp_servers]]\nname = \"kcap-plans\""));
        Write(harnesses.Of<MuseHarness>().Paths.SettingsJson, """{ "mcp_servers": { "kcap-plans": { "command": "kcap", "args": ["mcp","plans"] } } }""");

        var (issues, output) = await RunAsync(f, files: McpDoctorSection.DefaultRegistrations(harnesses));

        await Assert.That(issues).IsEqualTo(4);
        await Assert.That(output).Contains("'kcap-plans' (Grok Build)");
        await Assert.That(output).Contains($"'kcap-memory' (Grok Build) in {harnesses.Of<GrokHarness>().Paths.ConfigToml}: it is turned off");
        await Assert.That(output).Contains("'kcap-plans' (Mistral Vibe)");
        await Assert.That(output).Contains("'kcap-plans' (Muse)");

        static void Write(string path, string content) {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
    }

    [Test]
    public async Task Stale_scan_covers_codex_toml_kcap_entries_only() {
        using var f = Fixture.Create();
        var missing = Path.Combine(f.Dir, "gone", "kcap");
        var codex = Path.Combine(f.Dir, "config.toml");
        // LITERAL (single-quoted) TOML strings: `\` is an escape introducer in a basic
        // (double-quoted) string, so interpolating a Windows temp path into one produced
        // invalid TOML — Tomlyn threw, the never-throws reader returned [],
        // and this test reported 0 issues on the Windows CI leg. Production is unaffected
        // (the writer emits properly-escaped TOML via TomlSerializer); a literal string is
        // the canonical hand-written form for Windows paths and parses on every platform.
        File.WriteAllText(codex, $"""
            [mcp_servers.kcap-work]
            command = '{missing}'
            args = ["mcp", "--toolsets", "plans,review"]

            [mcp_servers.my-tool]
            command = '/also/gone/my-tool'
            """);

        var (issues, output) = await RunAsync(f, codexConfigPath: codex);

        await Assert.That(issues).IsEqualTo(1);
        await Assert.That(output).Contains("stale MCP registration 'kcap-work' (Codex)");
        await Assert.That(output).DoesNotContain("my-tool");
    }
}
