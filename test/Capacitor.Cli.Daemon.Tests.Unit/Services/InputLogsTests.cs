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

    /// <summary>Nothing of it is placed yet: the next process came before anyone read the row.</summary>
    [Test]
    public async Task A_log_with_a_replaced_processs_messages_outlives_its_source_and_the_month() {
        var logs = Logs(forHistory: true);

        foreach (var key in new[] { "ended", "stale", "read" }) {
            var log = logs.Open(key);
            log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(Guid.NewGuid(), "agent-1"), "run the tests"));
            log.ResetForNewProcess(1);
        }

        logs.Open("read").Acknowledge(0);
        logs.Delete("ended");
        logs.Delete("read");
        File.SetLastWriteTimeUtc(logs.PathFor("stale"), (Time.GetUtcNow() - TimeSpan.FromDays(90)).UtcDateTime);
        Logs(forHistory: true).Reap(NoneDisabled, []);

        await Assert.That(File.Exists(logs.PathFor("ended"))).IsTrue();
        await Assert.That(File.Exists(logs.PathFor("stale"))).IsTrue();
        await Assert.That(File.Exists(logs.PathFor("read"))).IsFalse();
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

        var path   = Sent("go");
        var placed = Logs(forHistory: true).Open("kept").Match(0, "line 0", "run the tests");
        File.SetUnixFileMode(path, UnixFileMode.None);

        var log = Logs(forHistory: true).Open("kept");
        log.Match(1, "line 1", "a message");
        await Assert.That(log.Match(0, "line 0", "run the tests")).IsEqualTo(LineStamp.Unplaced(0));
        await Assert.That(log.IsReady).IsFalse();

        if (beforeTheReset) Unlock(path);
        log.ResetForNewProcess(2);
        Unlock(path);

        await Assert.That(log.IsReady).IsTrue();

        foreach (var reader in new[] { log, Logs(forHistory: true).Open("kept") }) {
            await Assert.That(reader.Match(0, "line 0", "run the tests")).IsEqualTo(placed);
            await Assert.That(reader.Match(1, "line 1", "a message")).IsEqualTo(LineStamp.Unplaced(1));
            await Assert.That(reader.IsSuspended).IsFalse();
        }
    }

    /// <summary>The next process started the log over while the file was out of reach, and history has yet to read the rows of
    /// the one before.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    public async Task A_log_that_can_be_read_again_still_says_who_sent_what_no_reader_had_placed() {
        if (OperatingSystem.IsWindows()) return;

        var logs = Logs(forHistory: true);
        var path = logs.PathFor("kept");
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        var log = logs.Open("kept");
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(first, "agent-1"), "run the tests"));
        log.ResetForNewProcess(1);
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(second, "agent-1"), "and the linter"));
        File.SetUnixFileMode(path, UnixFileMode.None);

        log = Logs(forHistory: true).Open("kept");
        log.ResetForNewProcess(2);
        Unlock(path);

        await Assert.That(log.IsReady).IsTrue();
        await Assert.That(log.Match(0, "line 0", "run the tests")?.DispatchId).IsEqualTo(first);
        await Assert.That(log.Match(1, "line 1", "and the linter")?.DispatchId).IsEqualTo(second);
        await Assert.That(log.IsSuspended).IsFalse();
    }

    /// <summary>Until both can be read, nothing says where the first process ended and the second began.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Two_logs_that_could_not_be_read_each_keep_their_own_processs_messages(bool firstAlone) {
        if (OperatingSystem.IsWindows()) return;

        var path = Logs(forHistory: true).PathFor("kept");
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        var log = Logs(forHistory: true).Open("kept");
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(first, "agent-1"), "go"));
        File.SetUnixFileMode(path, UnixFileMode.None);

        log = Logs(forHistory: true).Open("kept");
        log.ResetForNewProcess(1);
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(second, "agent-1"), "go"));
        var older = Aside(path).Single();
        File.SetUnixFileMode(path, UnixFileMode.None);

        log = Logs(forHistory: true).Open("kept");
        log.ResetForNewProcess(2);
        var newer = Aside(path).Single(file => file != older);

        File.SetUnixFileMode(firstAlone ? older : newer, OwnerOnly);
        Time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(log.IsReady).IsFalse();
        Unlock(path);
        await Assert.That(log.IsReady).IsTrue();

        await Assert.That(log.Match(1, "line 1", "go")?.DispatchId).IsEqualTo(second);
        await Assert.That(log.Match(0, "line 0", "go")?.DispatchId).IsEqualTo(first);
    }

    /// <summary>The row may be the other process's, and the server is told as it is read.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    public async Task A_row_is_given_to_no_one_while_another_log_cannot_be_read() {
        if (OperatingSystem.IsWindows()) return;

        var path = Sent("go");
        File.SetUnixFileMode(path, UnixFileMode.None);
        var log = Logs(forHistory: true).Open("kept");
        log.ResetForNewProcess(2);
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(Guid.NewGuid(), "agent-1"), "go"));
        var older = Aside(path).Single();
        File.SetUnixFileMode(path, UnixFileMode.None);
        log = Logs(forHistory: true).Open("kept");
        log.ResetForNewProcess(3);

        File.SetUnixFileMode(older, OwnerOnly);
        Time.Advance(TimeSpan.FromSeconds(1));

        await Assert.That(log.Match(2, "line 2", "go")).IsEqualTo(LineStamp.Unplaced(2));
    }

    /// <summary>The next process's paste is under way as the file becomes readable, and its place can be one the file has too.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    public async Task A_paste_that_never_starts_takes_back_its_own_message_and_no_recovered_one() {
        if (OperatingSystem.IsWindows()) return;

        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        var path = Logs(forHistory: true).PathFor("kept");
        var log  = Logs(forHistory: true).Open("kept");
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(first, "agent-1"), "run the tests"));
        File.SetUnixFileMode(path, UnixFileMode.None);

        log = Logs(forHistory: true).Open("kept");
        log.ResetForNewProcess(1);
        var pasting = log.AppendPending(InputAuthor.Dispatch(Guid.NewGuid(), "agent-1"), "never pasted");
        Unlock(path);
        await Assert.That(log.IsReady).IsTrue();
        log.Abandon(pasting);
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(second, "agent-1"), "and the linter"));

        await Assert.That(log.Match(0, "line 0", "run the tests")?.DispatchId).IsEqualTo(first);
        await Assert.That(log.Match(1, "line 1", "and the linter")?.DispatchId).IsEqualTo(second);
    }

    [Test, RunOn(OS.Linux | OS.MacOS)]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_log_out_of_reach_is_not_taken_for_none(bool processStarts) {
        if (OperatingSystem.IsWindows()) return;

        var path      = Sent("go");
        var placed    = Logs(forHistory: true).Open("kept").Match(0, "line 0", "run the tests");
        var directory = Path.GetDirectoryName(path)!;
        InputLog? found;

        File.SetUnixFileMode(directory, UnixFileMode.None);

        try {
            found = Logs(forHistory: true).Find("kept");
            if (processStarts) found!.ResetForNewProcess(1);
            await Assert.That(found?.IsReady).IsFalse();
        } finally {
            File.SetUnixFileMode(directory, OwnerOnly | UnixFileMode.UserExecute);
        }

        Time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(found!.IsReady).IsTrue();
        await Assert.That(found.Match(0, "line 0", "run the tests")).IsEqualTo(placed);
        await Assert.That(found.Match(1, "line 1", "go")?.DispatchId is null).IsEqualTo(processStarts);
        await Assert.That(Logs(forHistory: true).Find("none")).IsNull();
    }

    /// <summary>The unreadable file still has a message of the last process waiting for its row, and the new process was
    /// sent the same words by someone else. History can be on or off by then.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_daemon_that_starts_after_an_unreadable_log_gives_no_row_to_an_older_message(bool forHistory) {
        if (OperatingSystem.IsWindows()) return;

        var path   = Sent("go");
        var placed = Logs(forHistory: true).Open("kept").Match(0, "line 0", "run the tests");
        File.SetUnixFileMode(path, UnixFileMode.None);
        Logs(forHistory: true).Open("kept").ResetForNewProcess(1);

        var next = Logs(forHistory).Find("kept")!;
        await Assert.That(next.Match(1, "line 1", "go")).IsEqualTo(LineStamp.Unplaced(1));

        next.ResetForNewProcess(2);
        var sent = Guid.NewGuid();
        next.MarkWritten(next.AppendPending(InputAuthor.Dispatch(sent, "agent-1"), "go on"));
        Unlock(path);

        var last = Logs(forHistory: true).Open("kept");
        await Assert.That(last.IsReady).IsTrue();
        await Assert.That(last.Match(0, "line 0", "run the tests")).IsEqualTo(placed);
        await Assert.That(last.Match(2, "line 2", "go on")?.DispatchId).IsEqualTo(sent);
    }

    /// <summary>The older one can be read again first, and the disk can refuse what is taken from it.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    public async Task Two_logs_that_could_not_be_read_both_still_say_who_sent_their_lines() {
        if (OperatingSystem.IsWindows()) return;

        var path      = Sent("go");
        var directory = Path.GetDirectoryName(path)!;
        var placed    = Logs(forHistory: true).Open("kept").Match(0, "line 0", "run the tests");
        File.SetUnixFileMode(path, UnixFileMode.None);

        var second = Logs(forHistory: true).Open("kept");
        second.ResetForNewProcess(1);
        second.MarkWritten(second.AppendPending(InputAuthor.Dispatch(Guid.NewGuid(), "agent-1"), "go on"));
        var later = second.Match(1, "line 1", "go on");
        second.MarkWritten(second.AppendPending(InputAuthor.Dispatch(Guid.NewGuid(), "agent-1"), "go"));
        var first = Aside(path).Single();
        File.SetUnixFileMode(path, UnixFileMode.None);

        var third = Logs(forHistory: true).Open("kept");
        third.ResetForNewProcess(2);
        await Assert.That(Logs().Open("kept").Match(2, "line 2", "go")).IsEqualTo(LineStamp.Unplaced(2));

        File.SetUnixFileMode(first, OwnerOnly);
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        try {
            Time.Advance(TimeSpan.FromSeconds(1));
            await Assert.That(third.IsReady).IsFalse();
        } finally {
            File.SetUnixFileMode(directory, OwnerOnly | UnixFileMode.UserExecute);
        }

        // As if it had been killed there.
        var fourth = Logs(forHistory: true).Open("kept");
        await Assert.That(fourth.IsReady).IsFalse();
        Unlock(path);
        await Assert.That(fourth.IsReady).IsTrue();

        foreach (var reader in new[] { fourth, Logs(forHistory: true).Open("kept") }) {
            await Assert.That(reader.Match(0, "line 0", "run the tests")).IsEqualTo(placed);
            await Assert.That(reader.Match(1, "line 1", "go on")).IsEqualTo(later);
            await Assert.That(reader.Match(2, "line 2", "go")).IsEqualTo(LineStamp.Unplaced(2));
        }

        await Assert.That(Aside(path)).IsEmpty();
    }

    /// <summary>The server is told as the row is read. History waits for the file, and a restart before that says the same.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    public async Task A_sender_that_cannot_be_written_down_keeps_history_waiting_until_it_is() {
        if (OperatingSystem.IsWindows()) return;

        var directory = Path.GetDirectoryName(Sent("go"))!;
        var log       = Logs(forHistory: true).Open("kept");
        LineStamp? told;
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        try {
            told = log.Match(1, "line 1", "go");
            await Assert.That(log.IsReady).IsFalse();
            await Assert.That(Logs(forHistory: true).Open("kept").Match(1, "line 1", "go")).IsEqualTo(told);
        } finally {
            File.SetUnixFileMode(directory, OwnerOnly | UnixFileMode.UserExecute);
        }

        Time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(log.IsReady).IsTrue();
        await Assert.That(told?.DispatchId).IsNotNull();
        await Assert.That(Logs(forHistory: true).Open("kept").Match(1, "line 1", "go")).IsEqualTo(told);
    }

    /// <summary>What the server is told has to be what the log says after a restart.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    public async Task A_replaced_processs_row_is_given_to_no_one_while_the_log_cannot_be_written() {
        if (OperatingSystem.IsWindows()) return;

        var directory = Path.GetDirectoryName(Sent("go"))!;
        var log       = Logs(forHistory: true).Open("kept");
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        try {
            log.ResetForNewProcess(2);
            await Assert.That(log.Match(1, "line 1", "go")).IsEqualTo(LineStamp.Unplaced(1));
        } finally {
            File.SetUnixFileMode(directory, OwnerOnly | UnixFileMode.UserExecute);
        }
    }

    /// <summary>The disk refused the first match, the server took its row, and the daemon was killed. Its recorder then goes
    /// on at the second row, ahead of history.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    public async Task Of_two_messages_with_the_same_words_neither_is_given_the_others_row_after_a_restart() {
        if (OperatingSystem.IsWindows()) return;

        var path      = Sent("go");
        var directory = Path.GetDirectoryName(path)!;
        var log       = Logs(forHistory: true).Open("kept");
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(Guid.NewGuid(), "agent-1"), "go"));
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        try {
            log.Match(1, "line 1", "go");
        } finally {
            File.SetUnixFileMode(directory, OwnerOnly | UnixFileMode.UserExecute);
        }

        var next = Logs(forHistory: true).Open("kept");
        await Assert.That(next.Match(2, "line 2", "go")).IsEqualTo(LineStamp.Unplaced(2));
        await Assert.That(next.Match(1, "line 1", "go")).IsEqualTo(LineStamp.Unplaced(1));
        await Assert.That(next.Match(0, "line 0", "run the tests")?.DispatchId).IsNotNull();
    }

    /// <summary>As above, but the second row was typed into the terminal, which the log only hears of as a suspension. It has
    /// one already, and the file must say so as soon as it can.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    public async Task A_typed_row_is_not_given_a_message_whose_match_could_not_be_written_down() {
        if (OperatingSystem.IsWindows()) return;

        var directory = Path.GetDirectoryName(Sent("go"))!;
        var log       = Logs(forHistory: true).Open("kept");
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        try {
            log.Match(1, "line 1", "go");
        } finally {
            File.SetUnixFileMode(directory, OwnerOnly | UnixFileMode.UserExecute);
        }

        log.Suspend("typed into the terminal");

        await Assert.That(Logs(forHistory: true).Open("kept").Match(2, "line 2", "go")).IsEqualTo(LineStamp.Unplaced(2));
    }

    /// <summary>The row can be read before its paste is marked written, and by then the disk may take the match.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    public async Task A_message_marked_written_after_its_row_writes_down_the_match_the_disk_refused() {
        if (OperatingSystem.IsWindows()) return;

        var logs      = Logs(forHistory: true);
        var log       = logs.Open("kept");
        var at        = log.AppendPending(InputAuthor.Dispatch(Guid.NewGuid(), "agent-1"), "go");
        var directory = Path.GetDirectoryName(logs.PathFor("kept"))!;
        LineStamp? told;
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        try {
            told = log.Match(1, "line 1", "go");
        } finally {
            File.SetUnixFileMode(directory, OwnerOnly | UnixFileMode.UserExecute);
        }

        log.MarkWritten(at);

        await Assert.That(told?.DispatchId).IsNotNull();
        await Assert.That(Logs(forHistory: true).Open("kept").Match(1, "line 1", "go")).IsEqualTo(told);
    }

    /// <summary>Beside a recent log, or alone, one moved aside is kept while history can still want it.</summary>
    [Test, RunOn(OS.Linux | OS.MacOS)]
    public async Task A_log_moved_aside_is_reaped_only_once_nobody_wants_it() {
        if (OperatingSystem.IsWindows()) return;

        var path  = Sent("go");
        File.SetUnixFileMode(path, UnixFileMode.None);
        Logs(forHistory: true).Open("kept").ResetForNewProcess(1);
        var aside = Aside(path).Single();
        File.SetLastWriteTimeUtc(aside, (Time.GetUtcNow() - TimeSpan.FromDays(90)).UtcDateTime);
        File.SetLastWriteTimeUtc(path, Time.GetUtcNow().UtcDateTime);

        Logs().Reap(NoneDisabled, []);
        await Assert.That(File.Exists(path) && File.Exists(aside)).IsTrue();

        File.Delete(path);
        Logs(forHistory: true).Reap(NoneDisabled, []);
        await Assert.That(File.Exists(aside)).IsTrue();

        Logs(forHistory: true).Reap(_ => true, []);
        await Assert.That(File.Exists(aside)).IsFalse();
    }

    /// <summary>One whose lines are in the log already waits for nothing, however long another takes.</summary>
    [Test, RunOn(OS.MacOS)]
    public async Task A_log_taken_back_that_cannot_be_deleted_is_not_taken_again() {
        if (!OperatingSystem.IsMacOS()) return;

        var path = Sent("go");
        File.SetUnixFileMode(path, UnixFileMode.None);
        Logs(forHistory: true).Open("kept").ResetForNewProcess(1);
        var first = Aside(path).Single();
        File.SetUnixFileMode(path, UnixFileMode.None);
        var log = Logs(forHistory: true).Open("kept");
        log.ResetForNewProcess(2);

        File.SetUnixFileMode(first, OwnerOnly);
        Chflags("uchg", first);

        try {
            Time.Advance(TimeSpan.FromSeconds(1));
            await Assert.That(log.IsReady).IsFalse();
            await Assert.That(File.Exists(first)).IsTrue();

            File.Delete(path);
            Time.Advance(TimeSpan.FromSeconds(1));
            await Assert.That(log.IsReady).IsFalse();
            await Assert.That(File.Exists(path)).IsFalse();
        } finally {
            Chflags("nouchg", first);
        }
    }

    static void Chflags(string flag, string file) {
        using var chflags = System.Diagnostics.Process.Start("/usr/bin/chflags", [flag, file]);
        chflags.WaitForExit();
    }

    static string[] Aside(string path) => Directory.GetFiles(Path.GetDirectoryName(path)!, "*" + InputLog.AsideSuffix);

    /// <summary>Makes the log readable again, wherever it is by now, and lets the next try come.</summary>
    void Unlock(string path) {
        if (OperatingSystem.IsWindows()) return;

        foreach (var file in Aside(path).Append(path).Where(File.Exists)) File.SetUnixFileMode(file, OwnerOnly);
        Time.Advance(TimeSpan.FromSeconds(1));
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
