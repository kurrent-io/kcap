using Capacitor.Cli.Core.Config;
using Capacitor.App.Platform.Mac;
using Capacitor.App.Services;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Codex;

namespace Capacitor.App.Tests.Unit.Services;

public class ApplicationIntegrationRefreshTests {
    [TempDir] public required TempDir Tmp { get; init; }

    sealed class Runner(Func<string, string[], ProcessResult> run) : IProcessRunner {
        public int Calls;
        public RunOptions? Options;
        public Task<ProcessResult> RunAsync(string fileName, string[] args, RunOptions options, CancellationToken ct) {
            Calls++;
            Options = options;
            return Task.FromResult(run(fileName, args));
        }
        public Task<StreamingResult> RunStreamingAsync(string fileName, string[] args, RunOptions options,
            Action<StreamedLine> onLine, CancellationToken ct) => throw new NotSupportedException();
    }

    [Test]
    [Arguments("exit")]
    [Arguments("timeout")]
    [Arguments("exception")]
    public async Task Failed_repair_reports_a_warning_and_retries_on_the_next_launch(string failure) {
        var config = new ConfigRoot(Tmp.CreateDir("config"), ManagedSource.None);
        var target = Tmp.PathTo("Applications/kcap.app");
        var fail = true;
        var runner = new Runner((_, _) => {
            if (fail && failure == "exception") throw new IOException("write failed");
            return fail ? new ProcessResult(1, "", "write failed", failure == "timeout") : new ProcessResult(0, "", "", false);
        });
        var refresh = new ApplicationIntegrationRefresh(config, runner);
        refresh.Schedule(target);
        var warning = await refresh.RunPendingAsync(target, CancellationToken.None);
        await Assert.That(warning).IsNotNull();
        await Assert.That(warning!).Contains("retry");
        await Assert.That(File.Exists(config.Path(ApplicationIntegrationRefresh.FileName))).IsTrue();
        fail = false;
        await Assert.That(await refresh.RunPendingAsync(target, CancellationToken.None)).IsNull();
        await refresh.RunPendingAsync(target, CancellationToken.None);
        await Assert.That(runner.Calls).IsEqualTo(2);
        await Assert.That(File.Exists(config.Path(ApplicationIntegrationRefresh.FileName))).IsFalse();
    }

    [Test]
    public async Task Cancelled_repair_propagates_and_keeps_the_retry_marker() {
        var config = new ConfigRoot(Tmp.CreateDir("config"), ManagedSource.None);
        var target = Tmp.PathTo("Applications/kcap.app");
        using var cancellation = new CancellationTokenSource();
        var runner = new Runner((_, _) => {
            cancellation.Cancel();
            return new ProcessResult(0, "", "", false);
        });
        var refresh = new ApplicationIntegrationRefresh(config, runner);
        refresh.Schedule(target);

        await Assert.That(async () => await refresh.RunPendingAsync(target, cancellation.Token)).Throws<OperationCanceledException>();
        await Assert.That(File.Exists(config.Path(ApplicationIntegrationRefresh.FileName))).IsTrue();
    }

    [Test]
    public async Task Another_bundle_does_not_consume_the_pending_repair() {
        var config = new ConfigRoot(Tmp.CreateDir("config"), ManagedSource.None);
        var runner = new Runner((_, _) => throw new InvalidOperationException("Wrong app must not refresh"));
        var refresh = new ApplicationIntegrationRefresh(config, runner);
        refresh.Schedule(Tmp.PathTo("Applications/kcap.app"));
        await refresh.RunPendingAsync(Tmp.PathTo("Downloads/kcap.app"), CancellationToken.None);
        await Assert.That(runner.Calls).IsEqualTo(0);
        await Assert.That(File.Exists(config.Path(ApplicationIntegrationRefresh.FileName))).IsTrue();
    }

    [Test]
    public async Task Migration_handoff_repairs_an_owned_Codex_MCP_entry_and_the_installed_copy_removes_the_user_Applications_copy() {
        var apps = Tmp.CreateDir("Applications");
        var userApps = Tmp.CreateDir("home/Applications");
        var old = Path.Combine(userApps, "kcap.app");
        static void Bundle(string root, string version) {
            Directory.CreateDirectory(Path.Combine(root, "Contents/MacOS"));
            File.WriteAllText(Path.Combine(root, "Contents/MacOS/kcap-desktop"), "app");
            File.WriteAllText(Path.Combine(root, "Contents/Info.plist"),
                $"<plist><dict><key>CFBundleIdentifier</key><string>io.kurrent.kcap</string><key>CFBundleVersion</key><string>{version}</string></dict></plist>");
        }
        Bundle(old, "1.1.0");
        var codex = Tmp.GetResolvedPath("home", ".codex", "config.toml");
        CodexConfigToml.RegisterKcapMcpServers(codex, () => Path.Combine(old, "Contents/MacOS/kcap"));
        var runner = new Runner((file, args) => {
            if (file == "ditto") {
                Bundle(args[1], "1.1.0");
            } else {
                if (args is not ["refresh", "--app-migration"]) throw new InvalidOperationException("Unexpected command");
                CodexConfigToml.RegisterKcapMcpServers(codex, () => file);
            }
            return new ProcessResult(0, "", "", false);
        });
        var config = new ConfigRoot(Tmp.CreateDir("config"), ManagedSource.None);
        var refresh = new ApplicationIntegrationRefresh(config, runner);
        var retirement = new ApplicationRetirement(config, TimeProvider.System, _ => []);
        var mover = new ApplicationsMover(runner, (from, to) => { Directory.Move(from, to); return true; }, apps,
            activate: (target, _) => { refresh.Schedule(target); return Task.FromResult(true); }, userApplicationsDir: userApps,
            retirement: retirement);
        var outcome = await mover.MoveAsync(old, CancellationToken.None);
        await Assert.That(outcome.Moved).IsTrue();
        await Assert.That(Directory.Exists(old)).IsTrue();
        await retirement.RunPendingAsync(outcome.InstalledPath, CancellationToken.None);
        await Assert.That(Directory.Exists(old)).IsFalse();
        await refresh.RunPendingAsync(outcome.InstalledPath, CancellationToken.None);
        var commands = CodexConfigToml.ReadMcpServerCommands(codex);
        await Assert.That(commands.Count).IsGreaterThan(0);
        await Assert.That(commands.All(command => command.Command == Path.Combine(apps, "kcap.app", "Contents", "MacOS", "kcap"))).IsTrue();
        await Assert.That(File.ReadAllText(codex)).DoesNotContain(userApps);
        await Assert.That(File.Exists(Tmp.PathTo("home/.codex/hooks.json"))).IsFalse();
    }

    /// The refresh's app-migration stdout is the notices the app shows, so a daemon still running a binary the
    /// update removed is named to a launch that finishes an update, not only a terminal.
    [Test]
    public async Task A_Windows_refresh_returns_the_notice_the_refresh_wrote_for_the_app() {
        var config = new ConfigRoot(Tmp.CreateDir("config"), ManagedSource.None);
        var root = Tmp.CreateDir("kcap");
        const string line = "Daemon 'a' is busy, so it still runs /gone/kcap, which this update removed; the next refresh repoints it.";
        var refresh = new ApplicationIntegrationRefresh(config, new Runner((_, _) => new ProcessResult(0, line + "\n", "", false)));
        refresh.Schedule(root);

        var notice = await refresh.RunPendingAsync(root, Path.Combine(root, "current", "bin", "kcap.exe"), CancellationToken.None);

        await Assert.That(notice).IsEqualTo(line);
    }

    /// A Velopack install names its root in the marker and ships its CLI under current\bin, two levels below it.
    [Test]
    public async Task A_Windows_install_is_refreshed_by_its_bundled_cli_and_the_marker_cleared() {
        var config = new ConfigRoot(Tmp.CreateDir("config"), ManagedSource.None);
        var root = Tmp.CreateDir("kcap");
        var cli = Path.Combine(root, "current", "bin", "kcap.exe");
        var ran = new List<(string File, string[] Args)>();
        var runner = new Runner((file, args) => {
            ran.Add((file, args));
            return new ProcessResult(0, "", "", false);
        });
        var refresh = new ApplicationIntegrationRefresh(config, runner);
        refresh.Schedule(root);

        var warning = await refresh.RunPendingAsync(root, cli, CancellationToken.None);

        await Assert.That(warning).IsNull();
        await Assert.That(ran.Count).IsEqualTo(1);
        await Assert.That(ran[0].File).IsEqualTo(cli);
        await Assert.That(ran[0].Args).IsEquivalentTo(["refresh", "--app-migration"]);
        await Assert.That(runner.Options!.EnvOverlay![ConfigRoot.ConfigDirEnvVar]).IsEqualTo(config.Directory);
        await Assert.That(File.Exists(config.Path(ApplicationIntegrationRefresh.FileName))).IsFalse();
    }

    /// <summary>A step that failed leaves the daemon another step deferred still waiting, so the notice about it
    /// rides with the warning rather than waiting for a run that exits 0.</summary>
    [Test]
    public async Task A_failed_Windows_refresh_keeps_the_notices_it_still_wrote() {
        var config = new ConfigRoot(Tmp.CreateDir("config"), ManagedSource.None);
        var root = Tmp.CreateDir("kcap");
        const string line = "Daemon 'a' is busy, so it still runs /gone/kcap, which this update removed; the next refresh repoints it.";
        var refresh = new ApplicationIntegrationRefresh(config, new Runner((_, _) => new ProcessResult(1, line + "\n", "hooks failed", false)));
        refresh.Schedule(root);

        var warning = await refresh.RunPendingAsync(root, Path.Combine(root, "current", "bin", "kcap.exe"), CancellationToken.None);

        await Assert.That(warning!).StartsWith(line);
        await Assert.That(warning!).Contains("retry");
        await Assert.That(File.Exists(config.Path(ApplicationIntegrationRefresh.FileName))).IsTrue();
    }

    /// <summary>A unit that only waits for its busy daemon is not a failed refresh: the run names what waits, and
    /// the marker stays for the launch that retries it.</summary>
    [Test]
    public async Task A_deferred_Windows_refresh_names_what_waits_and_keeps_the_marker() {
        var config = new ConfigRoot(Tmp.CreateDir("config"), ManagedSource.None);
        var root = Tmp.CreateDir("kcap");
        const string line = @"Daemon 'a' is busy, so it still runs C:\gone\kcap.exe, which this update removed; the next refresh repoints it.";
        var refresh = new ApplicationIntegrationRefresh(config, new Runner((_, _) => new ProcessResult(3, line + "\n", line + "\n", false)));
        refresh.Schedule(root);

        var warning = await refresh.RunPendingAsync(root, Path.Combine(root, "current", "bin", "kcap.exe"), CancellationToken.None);

        await Assert.That(warning).IsEqualTo(line);
        await Assert.That(File.Exists(config.Path(ApplicationIntegrationRefresh.FileName))).IsTrue();
    }

    [Test]
    public async Task A_failed_Windows_refresh_warns_and_keeps_the_marker_for_the_next_launch() {
        var config = new ConfigRoot(Tmp.CreateDir("config"), ManagedSource.None);
        var root = Tmp.CreateDir("kcap");
        var refresh = new ApplicationIntegrationRefresh(config, new Runner((_, _) => new ProcessResult(1, "", "hooks failed", false)));
        refresh.Schedule(root);

        var warning = await refresh.RunPendingAsync(root, Path.Combine(root, "current", "bin", "kcap.exe"), CancellationToken.None);

        await Assert.That(warning).IsNotNull();
        await Assert.That(warning!).Contains("retry");
        await Assert.That(File.Exists(config.Path(ApplicationIntegrationRefresh.FileName))).IsTrue();
    }

    [Test]
    public async Task A_marker_for_another_Windows_install_runs_nothing() {
        var config = new ConfigRoot(Tmp.CreateDir("config"), ManagedSource.None);
        var runner = new Runner((_, _) => throw new InvalidOperationException("Another install must not refresh"));
        var refresh = new ApplicationIntegrationRefresh(config, runner);
        refresh.Schedule(Tmp.CreateDir("other"));
        var root = Tmp.CreateDir("kcap");

        await Assert.That(await refresh.RunPendingAsync(root, Path.Combine(root, "current", "bin", "kcap.exe"), CancellationToken.None)).IsNull();
        await Assert.That(runner.Calls).IsEqualTo(0);
        await Assert.That(File.Exists(config.Path(ApplicationIntegrationRefresh.FileName))).IsTrue();
    }

    [Test]
    public async Task A_second_refresh_waits_for_the_first_then_skips_because_the_marker_is_gone() {
        var config = new ConfigRoot(Tmp.CreateDir("config"), ManagedSource.None);
        var target = Tmp.PathTo("Applications/kcap.app");
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var runner = new Runner((_, _) => {
            entered.TrySetResult();
            release.Task.Wait();
            return new ProcessResult(0, "", "", false);
        });
        var refresh = new ApplicationIntegrationRefresh(config, runner);
        refresh.Schedule(target);

        var first = Task.Run(() => refresh.RunPendingAsync(target, CancellationToken.None));
        await entered.Task;
        var second = refresh.RunPendingAsync(target, CancellationToken.None);
        await Task.Delay(300);
        await Assert.That(second.IsCompleted).IsFalse();
        release.SetResult();

        await Assert.That(await first).IsNull();
        await Assert.That(await second).IsNull();
        await Assert.That(runner.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task A_marker_with_a_trailing_separator_still_matches_the_bundle() {
        var config = new ConfigRoot(Tmp.CreateDir("config"), ManagedSource.None);
        var target = Tmp.PathTo("Applications/kcap.app");
        var runner = new Runner((_, _) => new ProcessResult(0, "", "", false));
        var refresh = new ApplicationIntegrationRefresh(config, runner);
        refresh.Schedule(target + Path.DirectorySeparatorChar);

        await refresh.RunPendingAsync(target, CancellationToken.None);

        await Assert.That(runner.Calls).IsEqualTo(1);
        await Assert.That(File.Exists(config.Path(ApplicationIntegrationRefresh.FileName))).IsFalse();
    }
}
