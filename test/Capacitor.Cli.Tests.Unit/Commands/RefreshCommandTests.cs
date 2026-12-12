using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Codex;

namespace Capacitor.Cli.Tests.Unit.Commands;

/// <summary>
/// <c>kcap refresh</c> runs every step against its own binary, keeps going past a failed or stalled
/// one, and reports which did not finish. Only an install that owns its plugin directory gets the
/// <c>.mcp.json</c> patch.
/// </summary>
public class RefreshCommandTests {
    [TempDir] public required TempDir Tmp { get; init; }

    sealed class RecordingRunner(Func<string[], ProcessResult>? answer = null) : IProcessRunner {
        public List<(string File, string[] Args)> Calls { get; } = [];

        public Task<ProcessResult> RunAsync(string fileName, string[] args, RunOptions options, CancellationToken ct) {
            Calls.Add((fileName, args));
            return Task.FromResult(answer?.Invoke(args) ?? new ProcessResult(0, "", "", false));
        }

        public Task<StreamingResult> RunStreamingAsync(string fileName, string[] args, RunOptions options,
            Action<StreamedLine> onLine, CancellationToken ct) => throw new NotSupportedException();
    }

    [Test]
    public async Task Every_step_runs_against_the_binary_in_order() {
        var runner = new RecordingRunner();
        var (stdout, stderr) = (new StringWriter(), new StringWriter());

        var exit = await new RefreshCommand(runner).RunAsync("/x/bin/kcap", InstallKind.Unknown, () => null, stdout, stderr);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(runner.Calls.Select(c => c.File).Distinct().Single()).IsEqualTo("/x/bin/kcap");
        await Assert.That(runner.Calls.Select(c => string.Join(' ', c.Args)).ToArray())
            .IsEquivalentTo(RefreshCommand.Steps.Select(s => string.Join(' ', s)).ToArray());
        await Assert.That(runner.Calls[^1].Args).IsEquivalentTo(["daemon", "service", "refresh"]);
        await Assert.That(stdout.ToString()).Contains("Refreshed agent integrations.");
    }

    /// <summary>The list the install scripts and refresh.js carried: one entry per vendor, Claude last
    /// among the plugins, then the daemon units.</summary>
    [Test]
    public async Task The_steps_cover_every_vendor_and_the_daemon() {
        var vendors = RefreshCommand.Steps.Where(s => s[0] == "plugin").Select(s => s.Length == 4 ? s[2] : "claude").ToArray();

        await Assert.That(vendors).IsEquivalentTo(
            ["--skills", "--codex", "--cursor", "--copilot", "--pi", "--opencode", "--gemini", "--kiro", "--antigravity", "--grok", "--mistral-vibe", "--muse", "claude"]);
        await Assert.That(RefreshCommand.Steps.Where(s => s[0] == "plugin").All(s => s[^1] == "--if-installed")).IsTrue();
    }

    [Test]
    public async Task A_failed_or_stalled_step_does_not_stop_the_rest_and_is_reported() {
        var runner = new RecordingRunner(args => args.Contains("--codex") ? new ProcessResult(2, "", "boom\n", false)
            : args.Contains("--kiro") ? new ProcessResult(-1, "", "", true)
            : new ProcessResult(0, "", "", false));
        var (stdout, stderr) = (new StringWriter(), new StringWriter());

        var exit = await new RefreshCommand(runner).RunAsync("/x/bin/kcap", InstallKind.Unknown, () => null, stdout, stderr);

        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(runner.Calls.Count).IsEqualTo(RefreshCommand.Steps.Count);
        await Assert.That(stderr.ToString()).Contains("kcap plugin install --codex --if-installed: exit 2 (boom)");
        await Assert.That(stderr.ToString()).Contains("kcap plugin install --kiro --if-installed: timed out");
    }

    [Test]
    public async Task App_migration_refresh_reports_errors_without_reloading_a_daemon_service() {
        var runner = new RecordingRunner(args => args.Contains("--mistral-vibe")
            ? new ProcessResult(1, "", "MCP write failed", false) : new ProcessResult(0, "", "", false));
        var stderr = new StringWriter();
        var exit = await new RefreshCommand(runner).RunAsync("/app/kcap", InstallKind.Unknown, () => null,
            TextWriter.Null, stderr, appMigration: true);
        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(runner.Calls.Where(c => c.Args[0] == "plugin").All(c => c.Args.Contains("--strict-refresh"))).IsTrue();
        await Assert.That(stderr.ToString()).Contains("MCP write failed");
    }

    /// <summary>A Windows unit refresh reloads nothing and is the only repair of a task an update moved, so
    /// the app's migration pass runs it; every other platform's daemon waits for the app's own lane.</summary>
    [Test]
    public async Task App_migration_refresh_runs_the_daemon_step_only_on_windows() {
        var runner = new RecordingRunner();

        await new RefreshCommand(runner).RunAsync("/app/kcap", InstallKind.Unknown, () => null,
            TextWriter.Null, TextWriter.Null, appMigration: true);

        var expected = OperatingSystem.IsWindows() ? new[] { "daemon service refresh" } : Array.Empty<string>();
        var daemon = runner.Calls.Where(c => c.Args[0] == "daemon").Select(c => string.Join(' ', c.Args)).ToArray();
        await Assert.That(daemon).IsEquivalentTo(expected);
    }

    /// <summary>The line a Codex-untrusted run writes is about what the harness now does, not about the refresh's
    /// own success, so it keeps standing after the refresh's own line.</summary>
    [Test]
    [Arguments(CodexHooksTrust.Untrusted, true)]
    [Arguments(CodexHooksTrust.Trusted, false)]
    [Arguments(CodexHooksTrust.Unknown, false)]
    public async Task An_untrusted_codex_is_named_after_the_refresh(CodexHooksTrust trust, bool named) {
        var stdout = new StringWriter();

        var exit = await new RefreshCommand(new RecordingRunner(), () => trust)
            .RunAsync("/x/bin/kcap", InstallKind.Unknown, () => null, stdout, TextWriter.Null);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length).IsEqualTo(named ? 2 : 1);
        await Assert.That(stdout.ToString().Contains("kcap plugin install --codex")).IsEqualTo(named);
        await Assert.That(stdout.ToString().StartsWith("Refreshed agent integrations.")).IsTrue();
    }

    /// <summary>The app's own run shows what the refresh wrote to stdout, so the human success line is not
    /// among it: the notices are.</summary>
    [Test]
    public async Task App_migration_stdout_carries_only_the_notices_the_app_shows() {
        var stdout = new StringWriter();

        var exit = await new RefreshCommand(new RecordingRunner(), () => CodexHooksTrust.Untrusted)
            .RunAsync("/app/kcap", InstallKind.Unknown, () => null, stdout, TextWriter.Null, appMigration: true);

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(stdout.ToString()).DoesNotContain("Refreshed agent integrations.");
        await Assert.That(stdout.ToString()).Contains("kcap plugin install --codex");
    }

    /// <summary>A daemon unit waiting for its busy daemon is not a failed step: it names what waits on stdout,
    /// where the app reads its notices, and the run reports a deferral rather than a failure.</summary>
    [Test]
    public async Task A_busy_daemon_defers_without_failing_the_refresh() {
        const string waiting = "Daemon 'a' is busy, so it still runs /gone/kcap, which this update removed; the next refresh repoints it.";
        var runner = new RecordingRunner(args => args[0] == "daemon"
            ? new ProcessResult(RefreshCommand.DeferredExit, "", waiting + "\n", false)
            : new ProcessResult(0, "", "", false));
        var (stdout, stderr) = (new StringWriter(), new StringWriter());

        var exit = await new RefreshCommand(runner).RunAsync("/x/bin/kcap", InstallKind.Unknown, () => null,
            stdout, stderr, appMigration: true);

        await Assert.That(exit).IsEqualTo(RefreshCommand.DeferredExit);
        await Assert.That(stderr.ToString()).IsEqualTo("");
        await Assert.That(stdout.ToString()).Contains(waiting);
    }

    [Test]
    public async Task A_script_install_points_the_plugin_config_at_its_binary() {
        Tmp.CreateFile("plugin/.mcp.json", """{"mcpServers":{"kcap-review":{"command":"kcap","args":["mcp","review"]}}}""");

        await new RefreshCommand(new RecordingRunner())
            .RunAsync("/x/bin/kcap", InstallKind.Script, () => Tmp.PathTo("plugin"), new StringWriter(), new StringWriter());

        await Assert.That(File.ReadAllText(Tmp.PathTo("plugin", ".mcp.json"))).Contains("\"/x/bin/kcap\"");
    }

    /// <summary>A dev build resolves the repository's own plugin directory, which must not be rewritten.</summary>
    [Test]
    public async Task An_unknown_install_leaves_the_plugin_config_alone() {
        const string shipped = """{"mcpServers":{"kcap-review":{"command":"kcap","args":["mcp","review"]}}}""";
        Tmp.CreateFile("plugin/.mcp.json", shipped);

        await new RefreshCommand(new RecordingRunner())
            .RunAsync("/x/bin/kcap", InstallKind.Unknown, () => Tmp.PathTo("plugin"), new StringWriter(), new StringWriter());

        await Assert.That(File.ReadAllText(Tmp.PathTo("plugin", ".mcp.json"))).IsEqualTo(shipped);
    }
}
