using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>What the log keeps across a session's life: its place among the messages written, the rows already placed,
/// and whether it may stamp at all, on disk as much as in memory</summary>
public class InputLogTests {
    static readonly Guid First  = Guid.Parse("40000000-0000-4000-8000-000000000001");
    static readonly Guid Second = Guid.Parse("40000000-0000-4000-8000-000000000002");
    const string Agent  = "4000000000004000800000000000000a";

    [TempDir] public required TempDir Tmp { get; init; }

    FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 11, 23, 10, 0, 0, TimeSpan.Zero));

    string LogPath => Tmp.PathTo("input-logs", "session.json");

    InputLog Open(bool keepsUnplaced = false) => new(LogPath, Time, keepsUnplaced: keepsUnplaced);

    InputLog Written(params (InputAuthor Author, string Text)[] messages) => Written(keepsUnplaced: false, messages);

    InputLog Written(bool keepsUnplaced, params (InputAuthor Author, string Text)[] messages) {
        var log = Open(keepsUnplaced);
        foreach (var (author, text) in messages) log.MarkWritten(log.AppendPending(author, text));

        return log;
    }

    [Test]
    public async Task Idle_and_end_of_file_do_not_resume_stamping() {
        var log = Written((InputAuthor.Dispatch(First, Agent), "run the tests"));
        log.Suspend("a raw Enter reached the terminal");

        Time.Advance(TimeSpan.FromHours(6));
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(Second, Agent), "and the linter"));

        await Assert.That(log.Match(4, "line 4", "run the tests")).IsEqualTo(LineStamp.Unplaced(4));
        await Assert.That(log.Match(5, "line 5", "and the linter")).IsEqualTo(LineStamp.Unplaced(5));
        await Assert.That(log.IsSuspended).IsTrue();
        await Assert.That(Open().IsSuspended).IsTrue();
    }

    [Test]
    public async Task A_new_process_resumes_stamping_from_the_first_line_after_it() {
        var log = Written((InputAuthor.Dispatch(First, Agent), "run the tests"));
        log.Suspend("a raw Enter reached the terminal");

        log.ResetForNewProcess(firstLine: 10);
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(Second, Agent), "run the tests"));

        await Assert.That(log.IsSuspended).IsFalse();
        await Assert.That(log.Match(9, "line 9", "run the tests")).IsNull();
        await Assert.That(log.Match(10, "line 10", "run the tests")).IsEqualTo(new LineStamp(10, Second, Agent, IsLocal: false));
        await Assert.That(log.IsSuspended).IsFalse();
    }

    /// <summary>A launch the daemon didn't claim is recorded from wherever its hook hands it over, and a recorder that
    /// starts at or before the process's first line has every row of its messages ahead of it</summary>
    [Test]
    public async Task An_unclaimed_process_is_stamped_by_a_recorder_that_reads_it_from_its_first_line() {
        var log = Open();
        log.ResetForNewProcess(firstLine: 10, claimed: false);
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(First, Agent), "run the tests"));

        await Assert.That(log.Covers(8)).IsFalse();
        await Assert.That(log.Covers(10)).IsTrue();
        await Assert.That(log.Match(10, "line 10", "run the tests")).IsEqualTo(new LineStamp(10, First, Agent, IsLocal: false));
    }

    /// <summary>The lines it starts past went through another recorder, so the next row may answer a message whose row
    /// that one sent, and a match against the oldest open message could be the wrong one</summary>
    [Test]
    public async Task An_unclaimed_process_a_recorder_takes_up_past_its_first_line_suspends() {
        var log = Open();
        log.ResetForNewProcess(firstLine: 10, claimed: false);
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(First, Agent), "run the tests"));
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(Second, Agent), "run the tests"));

        await Assert.That(log.Match(12, "line 12", "run the tests")).IsEqualTo(LineStamp.Unplaced(12));
        await Assert.That(log.IsSuspended).IsTrue();
    }

    [Test]
    public async Task An_unclaimed_process_waits_for_its_first_recorder_across_a_restart() {
        var log = Open();
        log.ResetForNewProcess(firstLine: 10, claimed: false);
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(First, Agent), "run the tests"));

        var restarted = Open();

        await Assert.That(restarted.Match(11, "line 11", "run the tests")).IsEqualTo(LineStamp.Unplaced(11));
        await Assert.That(restarted.IsSuspended).IsTrue();
    }

    /// <summary>A daemon that reads no follow mark would stamp for a recorder that started past the first line, so to
    /// it the log of a process still waiting for its first recorder reads as suspended</summary>
    [Test]
    public async Task An_unclaimed_processs_log_is_suspended_to_a_daemon_that_reads_no_follow_mark() {
        Open().ResetForNewProcess(firstLine: 10, claimed: false);
        await Assert.That(Open().IsSuspended).IsFalse();

        var state = JsonNode.Parse(File.ReadAllText(LogPath))!.AsObject();
        state.Remove("unfollowed");
        File.WriteAllText(LogPath, state.ToJsonString());

        var log = Open();

        await Assert.That(log.IsSuspended).IsTrue();
        await Assert.That(log.Match(10, "line 10", "run the tests")).IsEqualTo(LineStamp.Unplaced(10));
    }

    /// <summary>Its file is from a launch the daemon claimed, which no other recorder reads first</summary>
    [Test]
    public async Task A_log_written_without_the_follow_mark_reads_as_claimed() {
        Tmp.CreateFile(["input-logs", "session.json"], """
            {"first_line":10,"acknowledged_through":-1,"next_position":0,"suspended":null,"suspended_at":null,"entries":[],"matches":[]}
            """);

        var log = Open();

        await Assert.That(log.Covers(12)).IsTrue();
        await Assert.That(log.IsSuspended).IsFalse();
    }

    /// <summary>A session's next process is another agent with its own input stream. A row placed before it came, and
    /// delivered again after, still names the agent its dispatch went to, on disk as much as in memory</summary>
    [Test]
    public async Task Each_stamp_names_the_agent_its_dispatch_went_to() {
        const string next = "4000000000004000800000000000000b";
        var log = Written((InputAuthor.Dispatch(First, Agent), "run the tests"));
        await Assert.That(log.Match(3, "line 3", "run the tests")).IsEqualTo(new LineStamp(3, First, Agent, IsLocal: false));

        log.ResetForNewProcess(firstLine: 4);
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(Second, next), "and the linter"));
        var reopened = Open();

        await Assert.That(reopened.Match(3, "line 3", "run the tests")).IsEqualTo(new LineStamp(3, First, Agent, IsLocal: false));
        await Assert.That(reopened.Match(4, "line 4", "and the linter")).IsEqualTo(new LineStamp(4, Second, next, IsLocal: false));
    }

    /// <summary>History that fell behind reads the row again after the session's next process has started the log over.</summary>
    [Test]
    public async Task A_row_said_to_be_nobodys_stays_so_for_a_later_reader() {
        var log = Written(keepsUnplaced: true, (InputAuthor.Dispatch(First, Agent), "run the tests"));
        await Assert.That(log.Match(3, "line 3", "typed at the terminal")).IsEqualTo(LineStamp.Unplaced(3));

        log.ResetForNewProcess(firstLine: 4);

        await Assert.That(log.Match(3, "line 3", "typed at the terminal")).IsEqualTo(LineStamp.Unplaced(3));
        await Assert.That(Open(keepsUnplaced: true).Match(3, "line 3", "typed at the terminal")).IsEqualTo(LineStamp.Unplaced(3));
    }

    /// <summary>The next process can start before history has read the last one's rows, and its messages are its own.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_replaced_processs_rows_still_say_who_sent_them_to_history(bool restarted) {
        const string next = "4000000000004000800000000000000b";
        var log = Written(keepsUnplaced: true, (InputAuthor.Dispatch(First, Agent), "run the tests"));

        log.ResetForNewProcess(firstLine: 4);
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(Second, next), "run the tests"));
        if (restarted) log = Open(keepsUnplaced: true);

        await Assert.That(log.Match(3, "line 3", "run the tests")).IsEqualTo(new LineStamp(3, First, Agent, IsLocal: false));
        await Assert.That(log.Match(4, "line 4", "run the tests")).IsEqualTo(new LineStamp(4, Second, next, IsLocal: false));
    }

    [Test]
    public async Task Each_of_several_replaced_processes_keeps_its_own_messages() {
        var third = Guid.Parse("40000000-0000-4000-8000-000000000003");
        var log   = Written(keepsUnplaced: true, (InputAuthor.Dispatch(First, Agent), "run the tests"));

        log.ResetForNewProcess(firstLine: 4);
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(Second, Agent), "and the linter"));
        log.ResetForNewProcess(firstLine: 8);
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(third, Agent), "now commit"));

        await Assert.That(log.Match(2, "line 2", "run the tests")?.DispatchId).IsEqualTo(First);
        await Assert.That(log.Match(5, "line 5", "and the linter")?.DispatchId).IsEqualTo(Second);
        await Assert.That(log.Match(9, "line 9", "now commit")?.DispatchId).IsEqualTo(third);
    }

    /// <summary>A row nobody can account for ends the stamping of the process it came from, not of the one after it.</summary>
    [Test]
    public async Task A_replaced_processs_unplaced_row_leaves_the_next_process_stamping() {
        var log = Written(keepsUnplaced: true, (InputAuthor.Dispatch(First, Agent), "run the tests"));
        log.ResetForNewProcess(firstLine: 4);
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(Second, Agent), "and the linter"));

        await Assert.That(log.Match(2, "line 2", "typed at the terminal")).IsEqualTo(LineStamp.Unplaced(2));
        await Assert.That(log.Match(3, "line 3", "run the tests")).IsEqualTo(LineStamp.Unplaced(3));
        await Assert.That(log.IsSuspended).IsFalse();
        await Assert.That(log.Match(4, "line 4", "and the linter")?.DispatchId).IsEqualTo(Second);
    }

    [Test]
    public async Task A_suspended_processs_rows_stay_unplaced_once_it_is_replaced() {
        var log = Written(keepsUnplaced: true, (InputAuthor.Dispatch(First, Agent), "run the tests"));
        log.Suspend("a raw Enter reached the terminal");
        log.ResetForNewProcess(firstLine: 4);

        await Assert.That(log.Match(3, "line 3", "run the tests")).IsEqualTo(LineStamp.Unplaced(3));
        await Assert.That(log.IsSuspended).IsFalse();
    }

    /// <summary>A match against the oldest could then be the wrong one: its row may have been read with the match never
    /// written down.</summary>
    [Test]
    public async Task A_replaced_processs_messages_with_the_same_words_are_unplaced_after_a_restart() {
        var log = Written(keepsUnplaced: true, (InputAuthor.Dispatch(First, Agent), "run the tests"), (InputAuthor.Dispatch(Second, Agent), "run the tests"));
        log.ResetForNewProcess(firstLine: 4);

        await Assert.That(Open(keepsUnplaced: true).Match(3, "line 3", "run the tests")).IsEqualTo(LineStamp.Unplaced(3));
    }

    /// <summary>The write can end after its process was replaced, and an entry left pending would read as in doubt after a
    /// restart.</summary>
    [Test]
    public async Task A_write_that_ends_after_its_process_was_replaced_is_marked() {
        var log      = Open(keepsUnplaced: true);
        var position = log.AppendPending(InputAuthor.Dispatch(First, Agent), "run the tests");
        log.ResetForNewProcess(firstLine: 4);
        log.MarkWritten(position);

        await Assert.That(Open(keepsUnplaced: true).Match(3, "line 3", "run the tests")?.DispatchId).IsEqualTo(First);
    }

    /// <summary>Lines from before the first process this log followed are not its to answer for.</summary>
    [Test]
    public async Task Rows_from_before_the_logs_first_process_are_left_unstamped() {
        var log = Open(keepsUnplaced: true);
        log.ResetForNewProcess(firstLine: 4);

        await Assert.That(log.Match(3, "line 3", "typed at the terminal")).IsNull();
    }

    [Test]
    public async Task A_replaced_process_is_forgotten_once_its_lines_are_acknowledged() {
        var log = Written(keepsUnplaced: true, (InputAuthor.Dispatch(First, Agent), "run the tests"));
        log.ResetForNewProcess(firstLine: 4);
        log.Acknowledge(3);

        await Assert.That(log.Match(3, "line 3", "run the tests")).IsNull();
        await Assert.That(File.ReadAllText(LogPath)).DoesNotContain(First.ToString());
    }

    /// <summary>What a send repeats after the log started over does not depend on history having been on: the row is no
    /// longer the log's, whoever wrote the file.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Without_history_a_row_from_before_the_next_process_is_resent_unstamped(bool historyWasOn) {
        var log = Written(historyWasOn, (InputAuthor.Dispatch(First, Agent), "run the tests"));
        await Assert.That(log.Match(3, "line 3", "typed at the terminal")).IsEqualTo(LineStamp.Unplaced(3));

        var restarted = Open();
        restarted.ResetForNewProcess(firstLine: 4);

        await Assert.That(restarted.Match(3, "line 3", "typed at the terminal")).IsNull();
        await Assert.That(restarted.IsSuspended).IsFalse();
    }

    [Test]
    public async Task Suspension_survives_a_daemon_restart() {
        Written((InputAuthor.Dispatch(First, Agent), "run the tests")).Suspend("a raw Enter reached the terminal");

        var restarted = Open();

        await Assert.That(restarted.IsSuspended).IsTrue();
        await Assert.That(restarted.Match(3, "line 3", "run the tests")).IsEqualTo(LineStamp.Unplaced(3));
    }

    /// <summary>Nothing shows whether a write recorded as Pending reached the terminal, so its row may or may not come.
    /// One recorded as Written is known to have gone, and its row still matches after the restart</summary>
    [Test]
    public async Task A_Pending_entry_at_recovery_suspends() {
        Open().AppendPending(InputAuthor.Dispatch(First, Agent), "run the tests");

        await Assert.That(Open().IsSuspended).IsTrue();

        File.Delete(LogPath);
        Written((InputAuthor.Dispatch(First, Agent), "run the tests"));
        var recovered = Open();

        await Assert.That(recovered.IsSuspended).IsFalse();
        await Assert.That(recovered.Match(3, "line 3", "run the tests")).IsEqualTo(new LineStamp(3, First, Agent, IsLocal: false));
    }

    [Test]
    public async Task A_match_record_goes_only_after_the_line_is_acknowledged() {
        var log = Written((InputAuthor.Dispatch(First, Agent), "run the tests"), (InputAuthor.Dispatch(Second, Agent), "run the tests"));
        await Assert.That(log.Match(7, "line 7", "run the tests")).IsEqualTo(new LineStamp(7, First, Agent, IsLocal: false));

        log.Acknowledge(6);
        await Assert.That(Open().Match(7, "line 7", "run the tests")).IsEqualTo(new LineStamp(7, First, Agent, IsLocal: false));

        log.Acknowledge(7);
        var reopened = Open();

        // Delivered again after its ack, the line is the server's already, and it takes nothing from the next entry
        await Assert.That(log.Match(7, "line 7", "run the tests")).IsNull();
        await Assert.That(log.IsSuspended).IsFalse();
        await Assert.That(reopened.Match(8, "line 8", "run the tests")).IsEqualTo(new LineStamp(8, Second, Agent, IsLocal: false));
    }

    /// <summary>A line placed before that comes back changed is no longer the row that was placed. The line as it was
    /// still is, so its record goes on answering, but nothing new is placed</summary>
    [Test]
    public async Task A_mismatched_match_record_suspends() {
        var log = Written((InputAuthor.Dispatch(First, Agent), "run the tests"), (InputAuthor.Dispatch(Second, Agent), "and the linter"));
        await Assert.That(log.Match(7, "line 7", "run the tests")).IsNotNull();

        await Assert.That(log.Match(7, "line 7, rewritten", "run the tests")).IsEqualTo(LineStamp.Unplaced(7));
        await Assert.That(log.IsSuspended).IsTrue();
        await Assert.That(log.Match(7, "line 7", "run the tests")).IsEqualTo(new LineStamp(7, First, Agent, IsLocal: false));
        await Assert.That(log.Match(8, "line 8", "and the linter")).IsEqualTo(LineStamp.Unplaced(8));
    }

    [Test]
    public async Task The_log_holds_no_message_text() {
        const string secret = "deploy with the staging key and tell nobody";
        var log = Written((InputAuthor.Dispatch(First, Agent), secret), (InputAuthor.Owner, secret + " twice"));
        await Assert.That(log.Match(2, $$$"""{"type":"user","message":{"content":"{{{secret}}}"}}""", secret)).IsNotNull();

        var stored = await File.ReadAllTextAsync(LogPath);

        await Assert.That(stored).DoesNotContain("staging");
        await Assert.That(stored).DoesNotContain("nobody");
    }

    [Test]
    public async Task A_log_that_cannot_be_read_loads_suspended() {
        Tmp.CreateFile(Path.Combine("input-logs", "session.json"), "{ not json");

        await Assert.That(Open().IsSuspended).IsTrue();
    }

    [Test]
    public async Task The_daemons_own_text_consumes_its_entry_and_stamps_nothing() {
        var log = Written((InputAuthor.Daemon, "/compact"), (InputAuthor.Owner, "carry on"));

        await Assert.That(log.Match(3, "line 3", "/compact")).IsNull();
        await Assert.That(log.Match(4, "line 4", "carry on")).IsEqualTo(new LineStamp(4, null, null, IsLocal: true));
        await Assert.That(log.IsSuspended).IsFalse();
    }

    [Test]
    public async Task An_abandoned_entry_waits_for_no_row() {
        var log       = Open();
        var abandoned = log.AppendPending(InputAuthor.Dispatch(First, Agent), "never pasted");
        log.Abandon(abandoned);
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(Second, Agent), "pasted"));

        await Assert.That(log.Match(3, "line 3", "pasted")).IsEqualTo(new LineStamp(3, Second, Agent, IsLocal: false));
        await Assert.That(Open().IsSuspended).IsFalse();
    }

    [Test]
    public async Task A_line_that_is_not_a_persons_row_changes_nothing() {
        var log = Written((InputAuthor.Dispatch(First, Agent), "run the tests"));

        await Assert.That(log.Match(3, "an assistant line", null)).IsNull();
        await Assert.That(log.IsSuspended).IsFalse();
        await Assert.That(log.Match(4, "line 4", "run the tests")).IsEqualTo(new LineStamp(4, First, Agent, IsLocal: false));
    }

    static string[] Informed(CapturingLogger<InputLog> logger) {
        lock (logger.Entries) return [.. logger.Entries.Where(entry => entry.Level == LogLevel.Information).Select(entry => entry.Message)];
    }

    /// <summary>The week of comparison counts suspended sessions from the daemon's log, so a suspension says why once,
    /// however many rows go unstamped behind it, and a new process says it starts stamping again</summary>
    [Test]
    public async Task A_suspension_logs_its_reason_once() {
        var logger = new CapturingLogger<InputLog>();
        var log    = new InputLog(LogPath, Time, logger, key: "session-1");
        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(First, Agent), "run the tests"));

        await Assert.That(log.Match(3, "line 3", "typed at the terminal")).IsEqualTo(LineStamp.Unplaced(3));
        await Assert.That(log.Match(4, "line 4", "run the tests")).IsEqualTo(LineStamp.Unplaced(4));
        await Assert.That(log.Match(5, "line 5", "and again")).IsEqualTo(LineStamp.Unplaced(5));
        log.Suspend("a raw Enter reached the terminal");

        var suspended = Informed(logger);
        await Assert.That(suspended).Count().IsEqualTo(1);
        await Assert.That(suspended[0]).Contains("session-1");
        await Assert.That(suspended[0]).Contains("a person-authored row is not the next message");

        log.ResetForNewProcess(firstLine: 6);

        await Assert.That(Informed(logger)).Count().IsEqualTo(2);
        await Assert.That(Informed(logger)[1]).Contains("session-1");
        await Assert.That(Informed(logger)[1]).Contains("6");
    }

    [Test]
    public async Task A_log_that_cannot_be_written_warns_and_suspends() {
        var logger  = new CapturingLogger<InputLog>();
        var blocker = Tmp.CreateFile("blocker");
        var log     = new InputLog(Path.Combine(blocker, "session.json"), Time, logger, key: "session-1");

        log.MarkWritten(log.AppendPending(InputAuthor.Dispatch(First, Agent), "run the tests"));

        await Assert.That(log.IsSuspended).IsTrue();
        await Assert.That(logger.Entries.Count(entry => entry.Level == LogLevel.Warning)).IsEqualTo(1);
        await Assert.That(logger.Entries.Single(entry => entry.Level == LogLevel.Warning).Message).Contains("session-1");
    }

    /// <summary>A trailing newline is the submit's, not the message's, whichever side carries it</summary>
    [Test]
    public async Task Trailing_newlines_do_not_tell_texts_apart() {
        var log = Written((InputAuthor.Dispatch(First, Agent), "run the tests\n"), (InputAuthor.Dispatch(Second, Agent), "and the linter"));

        await Assert.That(log.Match(3, "line 3", "run the tests")).IsEqualTo(new LineStamp(3, First, Agent, IsLocal: false));
        await Assert.That(log.Match(4, "line 4", "and the linter\r\n")).IsEqualTo(new LineStamp(4, Second, Agent, IsLocal: false));
    }

    /// <summary>Claude Code records a long paste in a block, with tabs expanded, CRLF folded and zero-width characters
    /// dropped, so the row and its message compare in the receipt form</summary>
    [Test]
    public async Task A_paste_Claude_rewrites_still_takes_its_entry() {
        var log = Written((InputAuthor.Dispatch(First, Agent), "step one\r\n\tstep two\r\nstep\u200B three\r\nstep four"));
        const string recorded = "\n\n<pasted_content id=\"9f1c\">\nstep one\n    step two\nstep three\nstep four\n</pasted_content id=\"9f1c\">";

        await Assert.That(log.Match(5, "line 5", recorded)).IsEqualTo(new LineStamp(5, First, Agent, IsLocal: false));
        await Assert.That(log.IsSuspended).IsFalse();
    }

    [Test]
    public async Task A_row_that_differs_beyond_Claudes_rewrites_still_suspends() {
        var log = Written((InputAuthor.Dispatch(First, Agent), "step one\nstep two"));

        await Assert.That(log.Match(5, "line 5", "step one step two")).IsEqualTo(LineStamp.Unplaced(5));
        await Assert.That(log.IsSuspended).IsTrue();
    }
}
