using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>What a boot reaps of the logs earlier daemons left: only a log nobody has written for a month, and never one
/// a source still needs</summary>
public class InputLogsTests {
    [TempDir] public required TempDir Tmp { get; init; }

    FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 11, 23, 10, 0, 0, TimeSpan.Zero));

    InputLogs Logs(bool forHistory = false) => new(Tmp.PathTo("input-logs"), Time, forHistory, NullLogger.Instance);

    static bool NoneDisabled(string session) => false;

    string Left(InputLogs logs, string key, TimeSpan age) {
        var path = logs.PathFor(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}");
        File.SetLastWriteTimeUtc(path, (Time.GetUtcNow() - age).UtcDateTime);

        return path;
    }

    [Test]
    public async Task A_log_nobody_wrote_for_a_month_is_reaped_and_a_recent_one_is_kept() {
        var logs   = Logs();
        var stale  = Left(logs, "stale-session", InputLogs.Retention + TimeSpan.FromHours(1));
        var recent = Left(logs, "recent-session", InputLogs.Retention - TimeSpan.FromHours(1));

        logs.Reap(NoneDisabled, []);

        await Assert.That(File.Exists(stale)).IsFalse();
        await Assert.That(File.Exists(recent)).IsTrue();
    }

    /// <summary>A restored source's log is kept however old, including one whose key is hashed into its file name</summary>
    [Test]
    public async Task A_log_of_a_source_the_boot_restores_is_kept() {
        var logs     = Logs();
        var restored = Left(logs, "restored-session", TimeSpan.FromDays(90));
        var hashed   = Left(logs, "vendor/spelled:session", TimeSpan.FromDays(90));

        logs.Reap(NoneDisabled, ["restored-session", "vendor/spelled:session"]);

        await Assert.That(File.Exists(restored)).IsTrue();
        await Assert.That(File.Exists(hashed)).IsTrue();
    }

    [Test]
    public async Task A_log_this_daemon_holds_open_is_kept() {
        var logs = Logs();
        var held = Left(logs, "held-session", TimeSpan.FromDays(90));
        logs.Open("held-session");

        logs.Reap(NoneDisabled, []);

        await Assert.That(File.Exists(held)).IsTrue();
    }

    [Test]
    public async Task A_daemon_with_no_logs_yet_reaps_nothing() {
        Logs().Reap(NoneDisabled, []);

        await Assert.That(Directory.Exists(Tmp.PathTo("input-logs"))).IsFalse();
    }

    /// <summary>Only the log still knows who sent the row, however long history takes to come for it.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_log_owed_to_history_outlives_its_source_and_the_month(bool forHistory) {
        var logs = Logs(forHistory);
        Place(logs, "ended");
        Place(logs, "stale");
        Place(logs, "disabled");

        logs.Delete("ended");
        foreach (var key in new[] { "stale", "disabled" }) File.SetLastWriteTimeUtc(logs.PathFor(key), (Time.GetUtcNow() - TimeSpan.FromDays(90)).UtcDateTime);
        Logs(forHistory).Reap(session => session == "disabled", []);

        await Assert.That(File.Exists(logs.PathFor("ended"))).IsEqualTo(forHistory);
        await Assert.That(File.Exists(logs.PathFor("stale"))).IsEqualTo(forHistory);
        await Assert.That(File.Exists(logs.PathFor("disabled"))).IsFalse();
    }

    [Test, RunOn(OS.Linux | OS.MacOS)]
    public async Task A_log_that_cannot_be_read_now_may_be_owed_and_is_kept() {
        if (OperatingSystem.IsWindows()) return;

        var logs = Logs(forHistory: true);
        Place(logs, "stale");
        var path = logs.PathFor("stale");
        File.SetLastWriteTimeUtc(path, (Time.GetUtcNow() - TimeSpan.FromDays(90)).UtcDateTime);
        File.SetUnixFileMode(path, UnixFileMode.None);

        var next = Logs(forHistory: true);
        next.Reap(NoneDisabled, []);
        await Assert.That(File.Exists(path)).IsTrue();

        next.Delete("stale");
        await Assert.That(File.Exists(path)).IsTrue();
    }

    /// <summary>Whether the file can be read again before or after the next process starts, what it placed is still known.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_log_that_can_be_read_again_still_says_who_sent_the_lines(bool beforeTheReset) {
        if (OperatingSystem.IsWindows()) return;

        var logs = Logs(forHistory: true);
        Place(logs, "kept");
        var placed = logs.Open("kept").Match(0, "line 0", "run the tests");
        var path   = logs.PathFor("kept");
        File.SetUnixFileMode(path, UnixFileMode.None);

        var log = Logs(forHistory: true).Open("kept");
        log.Match(1, "line 1", "a message");
        await Assert.That(log.IsReady).IsFalse();

        if (beforeTheReset) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        log.ResetForNewProcess(2);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        await Assert.That(log.IsReady).IsTrue();

        foreach (var reader in new[] { log, Logs(forHistory: true).Open("kept") }) {
            await Assert.That(reader.Match(0, "line 0", "run the tests")).IsEqualTo(placed);
            await Assert.That(reader.Match(1, "line 1", "a message")).IsEqualTo(LineStamp.Unplaced(1));
            await Assert.That(reader.IsSuspended).IsEqualTo(!beforeTheReset);
        }
    }

    [Test, RunOn(OS.Linux | OS.MacOS)]
    public async Task A_log_out_of_reach_is_not_taken_for_none() {
        if (OperatingSystem.IsWindows()) return;

        var logs = Logs(forHistory: true);
        Place(logs, "kept");
        var placed    = logs.Open("kept").Match(0, "line 0", "run the tests");
        var directory = Path.GetDirectoryName(logs.PathFor("kept"))!;
        InputLog? found;

        File.SetUnixFileMode(directory, UnixFileMode.None);

        try {
            found = Logs(forHistory: true).Find("kept");
            await Assert.That(found?.IsReady).IsFalse();
        } finally {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await Assert.That(found!.IsReady).IsTrue();
        await Assert.That(found.Match(0, "line 0", "run the tests")).IsEqualTo(placed);
        await Assert.That(Logs(forHistory: true).Find("none")).IsNull();
    }

    /// <summary>The file still has a message of the last process waiting for its row, and the new process was sent the same
    /// words by someone else.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_daemon_that_starts_before_the_log_is_read_again_gives_no_row_to_an_older_message(bool directory) {
        if (OperatingSystem.IsWindows()) return;

        var logs = Logs(forHistory: true);
        Place(logs, "kept");
        var log    = logs.Open("kept");
        var placed = log.Match(0, "line 0", "run the tests");
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(Guid.NewGuid(), "agent-1"), "go"));

        var path     = directory ? Path.GetDirectoryName(logs.PathFor("kept"))! : logs.PathFor("kept");
        var readable = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, UnixFileMode.None);

        try {
            var blind = Logs(forHistory: true).Open("kept");
            blind.ResetForNewProcess(1);
            await Assert.That(blind.Match(1, "line 1", "go")).IsEqualTo(LineStamp.Unplaced(1));
        } finally {
            File.SetUnixFileMode(path, readable);
        }

        foreach (var next in new[] { Logs(forHistory: true).Find("kept")!, Logs(forHistory: true).Find("kept")! }) {
            await Assert.That(next.Match(0, "line 0", "run the tests")).IsEqualTo(placed);
            await Assert.That(next.Match(1, "line 1", "go")).IsEqualTo(LineStamp.Unplaced(1));
        }

        // The next process is followed as any other.
        var again = Logs(forHistory: true).Open("kept");
        again.ResetForNewProcess(2);
        await Assert.That(again.IsSuspended).IsFalse();
        await Assert.That(Logs(forHistory: true).Open("kept").IsSuspended).IsFalse();
    }

    /// <summary>The marker is what the next daemon goes by, so one that couldn't be left is left as soon as it can be.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    public async Task A_marker_that_could_not_be_left_is_left_once_it_can_be() {
        if (OperatingSystem.IsWindows()) return;

        var path    = Sent("go");
        var markers = Tmp.CreateDir("input-logs-missed");
        File.SetUnixFileMode(path, UnixFileMode.None);
        File.SetUnixFileMode(markers, UnixFileMode.None);

        try {
            var blind = Logs(forHistory: true).Open("kept");
            blind.ResetForNewProcess(1);
            File.SetUnixFileMode(markers, OwnerOnly | UnixFileMode.UserExecute);
            await Assert.That(blind.IsReady).IsFalse();
        } finally {
            File.SetUnixFileMode(markers, OwnerOnly | UnixFileMode.UserExecute);
            File.SetUnixFileMode(path, OwnerOnly);
        }

        await Assert.That(Logs(forHistory: true).Open("kept").Match(1, "line 1", "go")).IsEqualTo(LineStamp.Unplaced(1));
    }

    /// <summary>History can be turned off between the two daemons, and on again after them.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    public async Task A_daemon_without_history_goes_by_the_marker_and_clears_it() {
        if (OperatingSystem.IsWindows()) return;

        var path = Sent("go");
        File.SetUnixFileMode(path, UnixFileMode.None);
        Logs(forHistory: true).Open("kept").ResetForNewProcess(1);
        File.SetUnixFileMode(path, OwnerOnly);

        var without = Logs().Open("kept");
        await Assert.That(without.Match(1, "line 1", "go")).IsEqualTo(LineStamp.Unplaced(1));

        without.ResetForNewProcess(2);
        var sent = Guid.NewGuid();
        without.MarkWritten(without.AppendPending(InputAuthor.Dispatch(sent, "agent-1"), "go on"));

        await Assert.That(Logs(forHistory: true).Open("kept").Match(2, "line 2", "go on")?.DispatchId).IsEqualTo(sent);
    }

    /// <summary>The server is told as the row is read, and history can come for it after a restart, which knows only what
    /// was written.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    public async Task A_row_whose_sender_cannot_be_written_down_is_given_to_no_one_before_and_after_a_restart() {
        if (OperatingSystem.IsWindows()) return;

        var path      = Sent("go");
        var directory = Path.GetDirectoryName(path)!;
        var log       = Logs(forHistory: true).Open("kept");
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        try {
            await Assert.That(log.Match(1, "line 1", "go")).IsEqualTo(LineStamp.Unplaced(1));
        } finally {
            File.SetUnixFileMode(directory, OwnerOnly | UnixFileMode.UserExecute);
        }

        await Assert.That(Logs(forHistory: true).Open("kept").Match(1, "line 1", "go")).IsEqualTo(LineStamp.Unplaced(1));
        await Assert.That(log.Match(1, "line 1", "go")).IsEqualTo(LineStamp.Unplaced(1));
    }

    const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Leaves a log with <paramref name="text"/> sent and its row still to come.</summary>
    string Sent(string text) {
        var logs = Logs(forHistory: true);
        Place(logs, "kept");
        var log = logs.Open("kept");
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(Guid.NewGuid(), "agent-1"), text));

        return logs.PathFor("kept");
    }

    static void Place(InputLogs logs, string key) {
        var log = logs.Open(key);
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(Guid.NewGuid(), "agent-1"), "run the tests"));
        log.Match(0, "line 0", "run the tests");
    }
}
