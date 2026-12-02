using System.Diagnostics;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Core.Tests.Unit;

/// <summary>A stop request reaches only the watcher a pid file still names, and never a source a daemon has claimed.</summary>
public class WatcherStopTests {
    const string Key = "01a23566f4747f309a1c727096da71ac";

    [TempDir] public required TempDir Tmp { get; init; }

    [Test, ExcludeOn(OS.Windows)]
    [Arguments(false, false, true)]
    [Arguments(true, false, false)]
    [Arguments(false, true, false)]
    public async Task Signals_only_the_unclaimed_watcher_the_pid_file_names(bool recycled, bool claimed, bool stops) {
        var paths = new WatcherPaths(Tmp.CreateDir("watchers"));
        using var watcher = Process.Start(new ProcessStartInfo("/bin/sleep", "30") { UseShellExecute = false })!;

        try {
            var token = PidIdentity.Capture(watcher.Id) + (recycled ? "0" : "");
            await File.WriteAllTextAsync(paths.PidFile(Key), $"{watcher.Id}\n{token}\n");
            if (claimed) await Assert.That(new RecorderClaims(paths.Directory, TimeProvider.System).TryTake(Key, "daemon", isHosted: true)).IsTrue();

            WatcherStop.Request(paths, Key, TimeProvider.System);

            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(stops ? 10 : 1));
            var exited = true;
            try { await watcher.WaitForExitAsync(wait.Token); }
            catch (OperationCanceledException) { exited = false; }

            await Assert.That(exited).IsEqualTo(stops);
        } finally {
            if (!watcher.HasExited) watcher.Kill();
        }
    }

    /// <summary>Windows has no SIGTERM: the request reaches the watcher through its stop event, keyed by the pid its file
    /// names. A pid file with no start token is taken as the watcher's.</summary>
    [Test, RunOn(OS.Windows)]
    public async Task On_windows_the_request_reaches_the_watchers_stop_event() {
        var paths = new WatcherPaths(Tmp.CreateDir("watchers"));
        var pid   = Random.Shared.Next(1_000_000, int.MaxValue);
        var asked = new TaskCompletionSource();
        using var listener = WatcherStopSignal.Listen(pid, () => asked.TrySetResult());
        await File.WriteAllTextAsync(paths.PidFile(Key), $"{pid}\n");

        WatcherStop.Request(paths, Key, TimeProvider.System);

        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
