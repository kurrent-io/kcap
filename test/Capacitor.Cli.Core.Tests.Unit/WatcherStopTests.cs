using System.Diagnostics;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Core.Tests.Unit;

/// <summary>A stop request reaches only the watcher a pid file still names, and never a source a daemon has claimed.</summary>
[ExcludeOn(OS.Windows)]
public class WatcherStopTests {
    const string Key = "01a23566f4747f309a1c727096da71ac";

    [TempDir] public required TempDir Tmp { get; init; }

    [Test]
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
}
