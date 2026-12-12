using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.Install;
using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Commands;

/// <summary>
/// <c>kcap refresh</c>: brings the agent integrations a previous kcap installed up to this version, after
/// an install or update. The one list every installer runs — the npm postinstall and launcher, the install
/// scripts and a script install's <c>kcap update</c> — so a new integration is added here once.
///
/// <para>Each step is a separate <c>kcap</c> run with its own deadline, so one that fails or stalls never
/// stops the others. Every step is a no-op unless the user opted in earlier: the plugin steps carry
/// <c>--if-installed</c>, and the daemon step acts only on service units that are already installed.</para>
/// </summary>
public sealed class RefreshCommand(IProcessRunner runner, Func<CodexHooksTrust>? codexTrust = null) {
    /// <summary>The install's own runner, with the trust answer that needs no network and no <c>codex</c>
    /// child, so the refresh keeps its budget.</summary>
    public static RefreshCommand ForInstall(TimeProvider time, HarnessRegistry harnesses, AccountStore accounts) =>
        new(new ProcessRunner(time), () => harnesses.ById(HarnessId.Codex) is CodexHarness codex
            ? CodexHooksTrustCheck.Offline(accounts.TryLoad(), codex.Paths)
            : CodexHooksTrust.Unknown);

    internal static readonly IReadOnlyList<string[]> Steps = [
        ["plugin", "install", "--skills",      "--if-installed"],
        ["plugin", "install", "--codex",       "--if-installed"],
        ["plugin", "install", "--cursor",      "--if-installed"],
        ["plugin", "install", "--copilot",     "--if-installed"],
        ["plugin", "install", "--pi",          "--if-installed"],
        ["plugin", "install", "--opencode",    "--if-installed"],
        ["plugin", "install", "--gemini",      "--if-installed"],
        ["plugin", "install", "--kiro",        "--if-installed"],
        ["plugin", "install", "--antigravity", "--if-installed"],
        ["plugin", "install", "--grok",        "--if-installed"],
        ["plugin", "install", "--mistral-vibe", "--if-installed"],
        ["plugin", "install", "--muse",        "--if-installed"],
        ["plugin", "install",                  "--if-installed"],
        ["daemon", "service", "refresh"],
    ];

    static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The exit this command reports when the only step left undone is a daemon unit waiting for its
    /// daemon to go idle, which is what the daemon's own refresh reports for a deferral. Not a failed run: the
    /// caller that retries it is the next one.</summary>
    public const int DeferredExit = 3;

    /// <summary>Longer than the daemon step's own 85s deadline, so its last reload can finish.</summary>
    static readonly TimeSpan DaemonStepTimeout = TimeSpan.FromSeconds(90);

    static TimeSpan TimeoutFor(string[] step) => step[0] == "daemon" ? DaemonStepTimeout : StepTimeout;

    public Task<int> HandleAsync(string[] args) =>
        RunAsync(Environment.ProcessPath, InstallProvenance.Kind(), () => SetupCommand.ResolvePluginPath(), Console.Out, Console.Error, appMigration: args.Contains("--app-migration"));

    /// <param name="binaryPath">The kcap each step runs: this process's own binary.</param>
    /// <param name="kind">Only an npm or script install owns its plugin directory; a dev checkout's is
    /// left alone.</param>
    internal async Task<int> RunAsync(
            string? binaryPath, InstallKind kind, Func<string?> resolvePluginDir, TextWriter stdout, TextWriter stderr, bool appMigration = false) {
        if (string.IsNullOrEmpty(binaryPath)) {
            await stderr.WriteLineAsync("Cannot refresh: the kcap binary path is unknown.");
            return 1;
        }

        if (kind is InstallKind.Npm or InstallKind.Script && resolvePluginDir() is { } pluginDir) {
            var target = InstallPaths.Stabilize(binaryPath);
            if (PluginMcpConfigPatcher.Patch(pluginDir, target, out var error) == PluginMcpConfigPatcher.Outcome.Failed)
                await stderr.WriteLineAsync(
                    $"Could not point the Claude plugin's MCP entries at {target} ({error}); they keep launching `kcap` from PATH.");
        }

        var failed = new List<string>();
        string? deferred = null;

        foreach (var step in Steps.Where(step => !appMigration || RunsInAppMigration(step))) {
            ProcessResult result;
            try {
                var stepArgs = appMigration && step[0] != "daemon" ? [.. step, "--strict-refresh"] : step;
                result = await runner.RunAsync(binaryPath, stepArgs,
                    new RunOptions(Timeout: TimeoutFor(step)), CancellationToken.None);
            } catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) {
                failed.Add($"kcap {string.Join(' ', step)}: {ex.Message}");
                continue;
            }

            if (result.TimedOut)
                failed.Add($"kcap {string.Join(' ', step)}: timed out after {TimeoutFor(step).TotalSeconds:0}s");
            else if (result.ExitCode == DeferredExit && step[0] == "daemon")
                deferred = result.Stderr.Trim() is { Length: > 0 } waiting
                    ? waiting
                    : $"kcap {string.Join(' ', step)}: a service unit is waiting for its busy daemon, and is retried the next time this runs.";
            else if (result.ExitCode != 0)
                failed.Add($"kcap {string.Join(' ', step)}: exit {result.ExitCode}{LastLine(result.Stderr)}");
        }

        if (failed.Count > 0) {
            await stderr.WriteLineAsync("Some agent integrations were not refreshed:");
            foreach (var f in failed) await stderr.WriteLineAsync($"  {f}");
        } else if (deferred is null && !appMigration) {
            // The app's own run reads stdout as the notices it shows, so its success is the exit code alone.
            await stdout.WriteLineAsync("Refreshed agent integrations.");
        }

        // Where the app reads the notices it shows: a unit still running a binary the update removed is worth
        // saying, even though nothing about it failed.
        if (deferred is not null) await stdout.WriteLineAsync(deferred);

        // A refresh that rewrote Codex's hooks leaves them untrusted, which Codex reports as nothing being
        // recorded and nothing else at this moment says. Failing steps still get the line: it is about what
        // the harness now does, not about whether the refresh itself succeeded.
        if (codexTrust?.Invoke() == CodexHooksTrust.Untrusted)
            await stdout.WriteLineAsync(StatusGlyphs.ForConsole(StatusCommand.CodexUntrustedLine()));

        return failed.Count > 0 ? 1 : deferred is not null ? DeferredExit : 0;
    }

    /// <summary>
    /// The app's own migration pass leaves daemon units to its lifecycle lane, which reloads a daemon with
    /// the app's timing. A Windows refresh reloads nothing: it repoints a task whose daemon an update moved
    /// and is the only place that repair happens, so it runs there too.
    /// </summary>
    static bool RunsInAppMigration(string[] step) => step[0] != "daemon" || OperatingSystem.IsWindows();

    static string LastLine(string text) {
        var last = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return last is null ? "" : $" ({last})";
    }
}
