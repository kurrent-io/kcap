using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Recording.History;

namespace Capacitor.Cli.Tests.Integration;

/// <summary>The real <c>kcap-daemon</c> on a store the real <c>kcap watch</c> made. The two run different SQLite engines on
/// macOS.</summary>
public class DaemonHistoryTests {
    const string Session = "b1b2c3d4e5f60718293a4b5c6d7e8f90";

    static readonly string BuiltDaemon = typeof(DaemonHistoryTests).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .First(a => a.Key == "KcapDaemonDir").Value!;

    [TempDir]         public required TempDir         Tmp     { get; init; }
    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }
    [TempHome]        public required TempHome        Home    { get; init; }

    [Test]
    public async Task A_starting_daemon_finishes_deleting_what_a_watcher_recorded() {
        Skip.When(!OperatingSystem.IsMacOS() && !KcapProcess.RunsPublished, "the built daemon would download its SQLite engine");

        using var offline    = new RefusingPort();
        using var config     = new TempConfigRoot("daemon");
        using var store      = await OfflineSignIn.OpenHistoryAsync(config, offline.Url);
        var       transcript = Tmp.CreateFile("t.jsonl", string.Concat(new CodexRollout().NextTurn().Select(line => line + "\n")));

        await using (var watcher = await WatchedProcess.StartAsync(Daemons, config, Home, Tmp.PathTo("watchers"), offline.Url, Session, transcript, "codex", history: true)) {
            await WaitAsync(async () => await CountAsync(store) > 0, "the watcher to record", watcher.Log);
            await watcher.KillAsync();
        }

        var unfinished = LocalHistory.NoteDeletion(config.Root, Session);
        await Assert.That(unfinished).IsNotNull();

        // The daemon opens its store only once a server has taken it.
        await using var server = await DaemonHubHost.StartAsync();
        using var       _      = await OfflineSignIn.OpenHistoryAsync(config, server.Url);

        var psi = KcapProcess.DaemonStartInfo(BuiltDaemon, Daemons.Store, config.Root, "--name", "history");
        psi.Environment["HOME"]                  = Home.Path;
        psi.Environment[ProfileOverrides.UrlVar] = server.Url;
        psi.Environment[LocalHistory.EnvVar]     = "1";

        var       output = new ConcurrentQueue<string>();
        using var daemon = new Process { StartInfo = psi };
        daemon.OutputDataReceived += (_, line) => output.Enqueue(line.Data ?? "");
        daemon.ErrorDataReceived  += (_, line) => output.Enqueue(line.Data ?? "");
        daemon.Start();
        daemon.BeginOutputReadLine();
        daemon.BeginErrorReadLine();
        daemon.StandardInput.Close();

        try {
            await WaitAsync(async () => await CountAsync(store) == 0 && !File.Exists(unfinished), "the daemon to finish the deletion", () => string.Join('\n', output));
        } finally {
            daemon.Kill();
            await daemon.WaitForExitAsync();
        }
    }

    static async Task<int> CountAsync(ISessionHistory store) => await store.ReadAsync(Session, 0, CancellationToken.None).CountAsync();

    static async Task WaitAsync(Func<Task<bool>> done, string step, Func<string> log) {
        using var deadline = new CancellationTokenSource(BoundedWait.Deadline);

        while (!await done()) {
            try {
                await Task.Delay(20, deadline.Token);
            } catch (OperationCanceledException) {
                throw new TimeoutException($"Stalled waiting for {step}.\n--- log ---\n{log()}");
            }
        }
    }
}
