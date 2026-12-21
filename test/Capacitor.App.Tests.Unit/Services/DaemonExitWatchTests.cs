using System.Diagnostics;
using Capacitor.App.Services;
using Capacitor.Cli.Core;

namespace Capacitor.App.Tests.Unit.Services;

public class DaemonExitWatchTests {
    const string Name = "d";

    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }

    void WritePid(string content) => Daemons.CreateFile(Path.GetFileName(Daemons.Store.PidPath(Name)), content);

    /// A file that cannot be parsed may belong to a live daemon.
    [Test]
    [Arguments("not a pid", DaemonPresence.MayBeRunning)]
    [Arguments("", DaemonPresence.MayBeRunning)]
    [Arguments("2147483646\n", DaemonPresence.Gone)]
    [Arguments(null, DaemonPresence.Gone)]
    public async Task A_daemon_never_seen_is_judged_by_its_pid_file(string? pidFile, DaemonPresence expected) {
        if (pidFile is not null) WritePid(pidFile);

        await Assert.That(new DaemonExitWatch(Daemons.Store, Name).Read()).IsEqualTo(expected);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_process_seen_before_its_pid_file_went_is_still_ending(bool seenInFile) {
        var watch = new DaemonExitWatch(Daemons.Store, Name);
        if (seenInFile) {
            WritePid($"{Environment.ProcessId}\n{ProcessStartToken.ForCurrent()}\n");
            await Assert.That(watch.Read()).IsEqualTo(DaemonPresence.MayBeRunning);
            File.Delete(Daemons.Store.PidPath(Name));
        } else {
            watch.Saw(Environment.ProcessId);
        }

        await Assert.That(watch.Read()).IsEqualTo(DaemonPresence.Ending);
    }

    [Test]
    public async Task A_process_seen_earlier_is_gone_once_it_exits() {
        var watch = new DaemonExitWatch(Daemons.Store, Name);
        using var process = Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd" : "cat") {
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false,
        })!;
        watch.Saw(process.Id);
        await Assert.That(watch.Read()).IsEqualTo(DaemonPresence.Ending);

        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(watch.Read()).IsEqualTo(DaemonPresence.Gone);
    }
}
