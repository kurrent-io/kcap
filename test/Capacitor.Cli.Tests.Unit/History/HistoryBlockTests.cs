using Capacitor.Cli.Core;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Recording.History;
using Microsoft.Data.Sqlite;
using TUnit.Assertions.Enums;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Tests.Unit.History;

/// <summary>What goes wrong leaves history at its last commit and says where and why, and what can be put right goes on from
/// there.</summary>
public class HistoryBlockTests {
    const string Secret = "ghp_0123456789abcdefghijklmnopqrstuvwxyz";

    static readonly string[] Codex = HistoryTranscripts.Lines("codex");

    [TempDir] public required TempDir Tmp { get; init; }

    public enum Change { Rewritten, Shortened, Gone, ReplacedWithLonger }

    [Test]
    [Arguments(Change.Rewritten)]
    [Arguments(Change.Shortened)]
    [Arguments(Change.Gone)]
    [Arguments(Change.ReplacedWithLonger)]
    public async Task A_changed_transcript_adds_nothing_and_is_reported(Change change) {
        var text = HistoryTranscripts.Text(Codex[..20]);
        var path = Tmp.CreateFile("t.jsonl", text);

        using var machine = new HistoryMachine();
        await machine.RecordAsync(path);
        var recorded = await machine.TextAsync();

        switch (change) {
            case Change.Rewritten:          await File.WriteAllTextAsync(path, text[..^20] + "0000000000000000000\n"); break;
            case Change.Shortened:          await File.WriteAllTextAsync(path, HistoryTranscripts.Text(Codex[..10])); break;
            case Change.Gone:               File.Delete(path); break;
            case Change.ReplacedWithLonger: await File.WriteAllTextAsync(path, HistoryTranscripts.Text(Codex.Reverse())); break;
        }

        var recorder = await machine.RecordAsync(path);

        await Assert.That(recorder.Blocked).IsNotNull().And.Member(b => b.Reason, reason => reason.IsEqualTo(HistoryBlockReason.SourceChanged));
        await Assert.That(machine.Reported().Single()).IsEqualTo(recorder.Blocked);
        await Assert.That(recorder.Blocked!.Line).IsEqualTo(20);
        await Assert.That(await machine.TextAsync()).IsEquivalentTo(recorded, CollectionOrdering.Matching);

        // The same recorder carries on once the transcript is the recorded one again.
        await File.WriteAllTextAsync(path, HistoryTranscripts.Text(Codex));
        while (await recorder.StepAsync(final: true, CancellationToken.None)) { }

        await Assert.That(recorder.Blocked).IsNull();
        await Assert.That(machine.Reported()).IsEmpty();
        await Assert.That(await machine.TextAsync()).IsEquivalentTo(await Whole(), CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_quiet_transcript_that_grew_back_is_still_checked() {
        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..20]));
        using var machine = new HistoryMachine();
        var recorder = await machine.RecordAsync(path);

        File.Delete(path);
        await recorder.StepAsync(final: false, CancellationToken.None);
        await Assert.That(recorder.Blocked!.Reason).IsEqualTo(HistoryBlockReason.SourceChanged);

        await File.WriteAllTextAsync(path, HistoryTranscripts.Text(Codex[..20]));
        await recorder.StepAsync(final: false, CancellationToken.None);
        await Assert.That(recorder.Blocked).IsNull();
    }

    /// <summary>Recorded history does not need the transcript it was read from.</summary>
    [Test]
    public async Task History_reads_the_same_without_its_transcript() {
        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex));
        using var machine = new HistoryMachine();
        await machine.RecordAsync(path);
        var recorded = await machine.TextAsync();

        File.Delete(path);

        await Assert.That(recorded.Count).IsGreaterThan(Codex.Length / 2);
        await Assert.That(await machine.TextAsync()).IsEquivalentTo(recorded, CollectionOrdering.Matching);

        var ranges = await machine.Store().ReadRangesAsync(HistoryMachine.Session, CancellationToken.None).ToListAsync();
        await Assert.That(ranges[^1].ToLine).IsEqualTo(Codex.Length);
    }

    [Test]
    public async Task A_damaged_checkpoint_stops_the_source_and_keeps_its_history() {
        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..20]));
        using var machine = new HistoryMachine();
        await machine.RecordAsync(path);
        var recorded = await machine.TextAsync();

        await using (var db = new SqliteConnection($"Data Source={machine.Database()};Pooling=False")) {
            await db.OpenAsync();
            await using var damage = db.CreateCommand();
            damage.CommandText = """
                UPDATE eventuous_messages SET json_data = replace(json_data, '"model":"', '"model":"x')
                WHERE stream_id = (SELECT stream_id FROM eventuous_streams WHERE stream_name LIKE 'source:%')
                """;
            await Assert.That(await damage.ExecuteNonQueryAsync()).IsGreaterThan(0);
        }

        await File.AppendAllTextAsync(path, HistoryTranscripts.Text(Codex[20..]));
        var recorder = await machine.RecordAsync(path);

        await Assert.That(recorder.Blocked!.Reason).IsEqualTo(HistoryBlockReason.CheckpointUnusable);
        await Assert.That(machine.Reported().Single().Reason).IsEqualTo(HistoryBlockReason.CheckpointUnusable);
        await Assert.That(await machine.TextAsync()).IsEquivalentTo(recorded, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_full_disk_stops_at_the_last_commit_and_goes_on_when_there_is_room() {
        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex));
        var full = false;

        using var machine = new HistoryMachine();
        machine.Reader  = new() { MaxLines = 8 };
        machine.Through = store => new FaultyHistory(store) {
            Before = _ => full ? new(HistoryBlockReason.StorageFull, "no space left") : null,
        };

        var recorder = machine.Recorder(path);
        await recorder.StepAsync(final: true, CancellationToken.None);
        full = true;

        // A full disk can have no room for the report either.
        var reports = new HistoryLocation(machine.Config.Root).BlockedDirectory;
        await File.WriteAllTextAsync(reports, "");
        await recorder.StepAsync(final: true, CancellationToken.None);
        File.Delete(reports);
        await Assert.That(machine.Reported()).IsEmpty();

        await recorder.StepAsync(final: true, CancellationToken.None);
        await Assert.That(machine.Reported().Single()).IsEqualTo(recorder.Blocked);

        await Assert.That(recorder.Blocked).IsNotNull();
        await Assert.That((recorder.Blocked!.Reason, recorder.Blocked.Line)).IsEqualTo((HistoryBlockReason.StorageFull, 8));
        await Assert.That((await machine.EventsAsync()).Max(e => e.Event.Line)).IsLessThan(8);

        full = false;
        while (await recorder.StepAsync(final: true, CancellationToken.None)) { }

        await Assert.That(recorder.Blocked).IsNull();
        await Assert.That(await machine.TextAsync()).IsEquivalentTo(await Whole(), CollectionOrdering.Matching);
    }

    /// <summary>The line is held at its own place: the ones ahead of it are history, and none after it is until it is.</summary>
    [Test]
    public async Task A_line_redaction_cannot_finish_holds_the_source_there() {
        var held = """{"timestamp":"2026-09-04T09:00:50.000Z","type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"key SECRET"}]}}""".Replace("SECRET", Secret);
        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..4]));
        var clock = new SwitchableRedactionClock { Exhausted = false };

        using var machine = new HistoryMachine { RedactionClock = clock };
        var recorder = machine.Recorder(path);
        while (await recorder.StepAsync(final: false, CancellationToken.None)) { }
        var before = await machine.TextAsync();

        await File.AppendAllTextAsync(path, HistoryTranscripts.Text([held, .. Codex[4..8]]));
        clock.Exhausted = true;
        await recorder.StepAsync(final: false, CancellationToken.None);

        await Assert.That((recorder.Blocked!.Reason, recorder.Blocked.Line)).IsEqualTo((HistoryBlockReason.RedactionHeld, 4));
        await Assert.That(await machine.TextAsync()).IsEquivalentTo(before, CollectionOrdering.Matching);

        clock.Exhausted = false;

        for (var i = 0; i < 500 && recorder.Blocked is not null; i++) {
            machine.Time.Advance(TimeSpan.FromMinutes(5));
            await recorder.StepAsync(final: false, CancellationToken.None);
            await Task.Delay(10);
        }

        while (await recorder.StepAsync(final: false, CancellationToken.None)) { }
        var events = await machine.EventsAsync();

        await Assert.That(recorder.Blocked).IsNull();
        await Assert.That(events.Single(e => e.Event.Line == 4).Event.Payload.GetRawText()).Contains(SecretRedactor.RedactedMarker);
        await Assert.That(events.Max(e => e.Event.Line)).IsGreaterThan(4);
        await Assert.That(machine.FilesHolding(Secret)).IsEmpty();
    }

    /// <summary>Every file under the configuration root, the database's log and the reports included.</summary>
    [Test]
    public async Task No_file_holds_a_secret_or_a_line_as_written() {
        const string unread = "a field no projection reads";
        string[] lines = [
            """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"key SECRET"}]}}""",
            """{"type":"event_msg","payload":{"type":"exec_command_end","call_id":"c1","exit_code":0,"stdout":"token=SECRET"}}""",
            """{"type":"world_state","payload":{"note":"UNREAD"}}""",
            """{"type":"kcap_capture_loss","reason":"UNREAD","note":"UNREAD"}""",
            "not json, with SECRET",
            """{"type":"response_item","payload":{"type":"function_call_output","call_id":"c1","output":"SECRET"}}""",
        ];

        using var machine = new HistoryMachine();
        machine.Reader = new() { MaxLines = 1 };
        await machine.RecordAsync(Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(lines).Replace("SECRET", Secret).Replace("UNREAD", unread)));

        await Assert.That((await machine.EventsAsync()).Count).IsGreaterThan(1);
        await Assert.That(machine.FilesHolding(Secret)).IsEmpty();
        await Assert.That(machine.FilesHolding(unread)).IsEmpty();
        await Assert.That(string.Join('\n', machine.Log)).DoesNotContain(Secret);
    }

    [Test]
    public async Task Signing_in_as_someone_else_keeps_the_session_with_who_recorded_it() {
        var path  = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..10]));
        using var machine = new HistoryMachine();
        var recorder = await machine.RecordAsync(path);
        var (first, recorded) = (machine.SignedIn!, await machine.TextAsync());

        await File.AppendAllTextAsync(path, HistoryTranscripts.Text(Codex[10..]));
        machine.SignedIn = first with { Account = "GitHubApp:2" };
        await recorder.StepAsync(final: false, CancellationToken.None);
        var restarted = await machine.RecordAsync(path);

        await Assert.That(recorder.Blocked!.Reason).IsEqualTo(HistoryBlockReason.OtherIdentity);
        await Assert.That(restarted.Blocked!.Reason).IsEqualTo(HistoryBlockReason.OtherIdentity);
        await Assert.That(File.Exists(machine.Database())).IsFalse();

        machine.SignedIn = null;
        await Assert.That((await machine.RecordAsync(path)).Blocked!.Reason).IsEqualTo(HistoryBlockReason.SignedOut);

        machine.SignedIn = first;
        await Assert.That(await machine.TextAsync()).IsEquivalentTo(recorded, CollectionOrdering.Matching);
        await machine.RecordAsync(path);
        await Assert.That(await machine.TextAsync()).IsEquivalentTo(await Whole(), CollectionOrdering.Matching);
    }

    /// <summary>The claim moves while a recorder is on its way to the store, and the recorder it went to has the source open.</summary>
    [Test]
    public async Task A_recorder_that_lost_its_claim_on_the_way_leaves_the_source_alone() {
        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..10]));
        using var machine = new HistoryMachine();
        var asked  = 0;
        var holder = await machine.RecordAsync(path);
        var late   = machine.Recorder(path, mayRecord: () => asked++ == 0);

        await late.StepAsync(final: false, CancellationToken.None);
        await File.AppendAllTextAsync(path, HistoryTranscripts.Text(Codex[10..]));
        while (await holder.StepAsync(final: true, CancellationToken.None)) { }

        await Assert.That(late.Ended).IsTrue();
        await Assert.That(holder.Ended).IsFalse();
        await Assert.That(await machine.TextAsync()).IsEquivalentTo(await Whole(), CollectionOrdering.Matching);
    }

    /// <summary>A hook starts a watcher without history, so the claim is all that changes. What the next recorder needs to
    /// say who sent the lines is still owed to it.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_recorder_that_loses_its_claim_after_opening_records_nothing_more(bool whileReading) {
        var path  = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..10]));
        var mine  = true;
        var armed = false;
        var inner = new Placements();
        var stampers = new SharedRowStamper(inner);

        using var machine = new HistoryMachine();
        machine.Reader  = new(file => { if (armed && whileReading) mine = false; return File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); });
        machine.Through = store => new FaultyHistory(store) { Before = _ => { if (armed && !whileReading) mine = false; return null; } };

        var recorder = machine.Recorder(path, stamper: stampers, mayRecord: () => mine);
        while (await recorder.StepAsync(final: false, CancellationToken.None)) { }
        var (recorded, asked) = (await machine.TextAsync(), inner.Asked.Count);

        await File.AppendAllTextAsync(path, HistoryTranscripts.Text(Codex[10..]));
        armed = true;
        await recorder.StepAsync(final: false, CancellationToken.None);
        stampers.Sending.Acknowledged(Codex.Length);

        await Assert.That(recorder.Ended).IsTrue();
        await Assert.That(await machine.TextAsync()).IsEquivalentTo(recorded, CollectionOrdering.Matching);
        await Assert.That(inner.Through.Max()).IsEqualTo(9);
        if (whileReading) await Assert.That(inner.Asked.Count).IsEqualTo(asked);
    }

    /// <summary>A resume is judged afresh after a hook's exclusion, and never after a person's disable.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Only_a_persons_disable_gives_up_who_sent_the_lines(bool byPerson) {
        var path     = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..10]));
        var inner    = new Placements();
        var stampers = new SharedRowStamper(inner);
        using var machine = new HistoryMachine();
        var recorder = machine.Recorder(path, stamper: stampers);
        while (await recorder.StepAsync(final: false, CancellationToken.None)) { }
        stampers.Sending.Acknowledged(15);

        if (byPerson) DisabledSessions.Mark(HistoryMachine.Session, machine.Config.Root);
        else DisabledSessions.Exclude(HistoryMachine.Session, machine.Config.Root);
        await recorder.StepAsync(final: false, CancellationToken.None);

        await Assert.That(recorder.Ended).IsTrue();
        await Assert.That(inner.Through.Max()).IsEqualTo(byPerson ? 15 : 9);
    }

    [Test]
    public async Task History_waits_while_nothing_can_say_who_sent_the_lines() {
        var path  = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..10]));
        var inner = new Placements { Ready = () => false };
        using var machine = new HistoryMachine();
        var recorder = machine.Recorder(path, stamper: new SharedRowStamper(inner));

        while (await recorder.StepAsync(final: false, CancellationToken.None)) { }
        await Assert.That(machine.Reported().Single().Reason).IsEqualTo(HistoryBlockReason.StorageUnavailable);
        await Assert.That(await machine.EventsAsync()).IsEmpty();

        inner.Ready = () => true;
        while (await recorder.StepAsync(final: false, CancellationToken.None)) { }
        await Assert.That(machine.Reported()).IsEmpty();
        await Assert.That(await machine.EventsAsync()).IsNotEmpty();
    }

    [Test]
    public async Task History_waits_while_who_sent_the_lines_cannot_be_written_down() {
        var path  = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..10]));
        var inner = new Placements();
        inner.Ready = () => inner.Asked.Count == 0;
        using var machine = new HistoryMachine();
        var recorder = machine.Recorder(path, stamper: new SharedRowStamper(inner));

        while (await recorder.StepAsync(final: false, CancellationToken.None)) { }
        await Assert.That(machine.Reported().Single().Reason).IsEqualTo(HistoryBlockReason.StorageUnavailable);
        await Assert.That(await machine.EventsAsync()).IsEmpty();

        inner.Ready = () => true;
        while (await recorder.StepAsync(final: false, CancellationToken.None)) { }
        await Assert.That(machine.Reported()).IsEmpty();
        await Assert.That(await machine.EventsAsync()).IsNotEmpty();
    }

    [Test]
    public async Task A_recorder_that_loses_the_source_while_it_looks_who_sent_the_lines_places_none() {
        var path  = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..10]));
        var mine  = true;
        var inner = new Placements { Ready = () => !(mine = false) };
        using var machine = new HistoryMachine();
        var recorder = machine.Recorder(path, stamper: new SharedRowStamper(inner), mayRecord: () => mine);

        await recorder.StepAsync(final: false, CancellationToken.None);

        await Assert.That(recorder.Ended).IsTrue();
        await Assert.That(inner.Asked).IsEmpty();
    }

    /// <summary>Its successor can have the source by the time what held it up comes back.</summary>
    [Test]
    public async Task A_recorder_stopped_before_it_opened_the_source_reports_nothing() {
        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..10]));
        using var machine = new HistoryMachine();
        var asked    = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var identity = new TaskCompletionSource<HistoryIdentity?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var local = new LocalHistory(machine.Config.Root, () => { asked.TrySetResult(); return identity.Task; }, machine.Whereabouts, _ => throw new InvalidOperationException());
        using var stop  = new CancellationTokenSource();

        var keeping = local.KeepAsync(new(HistoryMachine.Session, null, path, "codex", null), new NoStamps(), machine.Time, machine.Context().Server, _ => { }, () => true, stop.Token);
        await asked.Task.WithinDeadlineAsync("the recorder to ask who is signed in");
        await stop.CancelAsync();
        identity.SetResult(null);
        await keeping.WithinDeadlineAsync("the recorder to stop");

        await Assert.That(machine.Reported()).IsEmpty();
    }

    [Test]
    public async Task A_recorder_that_loses_the_source_takes_its_own_report_back() {
        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..10]));
        var mine = true;
        var full = false;
        using var machine = new HistoryMachine();
        machine.Through = store => new FaultyHistory(store) {
            Before    = _ => full ? new(HistoryBlockReason.StorageFull, "no space left") : null,
            Reloading = () => full ? new(HistoryBlockReason.StorageFull, "no space left") : null,
        };
        var recorder = machine.Recorder(path, mayRecord: () => mine);
        while (await recorder.StepAsync(final: false, CancellationToken.None)) { }

        full = true;
        await File.AppendAllTextAsync(path, HistoryTranscripts.Text(Codex[10..]));
        await recorder.StepAsync(final: false, CancellationToken.None);
        await Assert.That(machine.Reported().Single()).IsEqualTo(recorder.Blocked);

        mine = false;
        await recorder.StepAsync(final: false, CancellationToken.None);
        await Assert.That(machine.Reported()).IsEmpty();
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    public async Task A_recorder_that_lost_the_source_leaves_its_successors_report(bool reads, bool storeFails) {
        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..10]));
        var fails = false;
        using var machine = new HistoryMachine();
        machine.Through = store => new FaultyHistory(store) { Reloading = () => fails ? new(HistoryBlockReason.StorageUnavailable, "busy") : null };
        var identity = machine.SignedIn;
        var stale    = await machine.RecordAsync(path);

        machine.SignedIn = null;
        await File.AppendAllTextAsync(path, "{\"half");
        await stale.StepAsync(final: false, CancellationToken.None);
        machine.SignedIn = identity;

        var next = machine.Recorder(path);
        await next.StepAsync(final: false, CancellationToken.None);
        var text = await File.ReadAllTextAsync(path);
        File.Delete(path);
        await next.StepAsync(final: false, CancellationToken.None);
        var reported = machine.Reported().Single();

        if (reads) await File.WriteAllTextAsync(path, text);
        fails = storeFails;
        machine.Time.Advance(TimeSpan.FromMinutes(5));
        await stale.StepAsync(final: false, CancellationToken.None);

        await Assert.That(reported).IsEqualTo(next.Blocked);
        await Assert.That(machine.Reported().Single()).IsEqualTo(reported);
    }

    [Test]
    public async Task Claude_records_that_repeat_with_other_counts_are_a_conflict() {
        static string Said(string uuid, int tokens) =>
            $$$$"""{"type":"assistant","uuid":"{{{{uuid}}}}","timestamp":"2026-09-04T09:00:00.000Z","message":{"role":"assistant","model":"m","content":[{"type":"text","text":"{{{{uuid}}}}"}],"usage":{"input_tokens":1,"output_tokens":{{{{tokens}}}}}}}""";

        const string first = "11111111-1111-4111-8111-111111111111", second = "22222222-2222-4222-8222-222222222222";
        const string prompt = """{"type":"user","uuid":"33333333-3333-4333-8333-333333333333","timestamp":"2026-09-04T09:00:01.000Z","message":{"role":"user","content":"go on"}}""";

        // The second record's usage repeats the first's, and its copy after a prompt does not.
        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text([Said(first, 5), Said(second, 5), prompt, Said(second, 5)]));
        using var machine = new HistoryMachine();

        await Assert.That((await machine.RecordAsync(path, "claude")).Blocked).IsNull();
        await File.AppendAllTextAsync(path, HistoryTranscripts.Text([Said(second, 6)]));
        var blocked = (await machine.RecordAsync(path, "claude")).Blocked;

        await Assert.That((blocked?.Reason, blocked?.Line)).IsEqualTo((HistoryBlockReason.EventConflict, 4));
    }

    /// <summary>Nothing new to record is recovery too, a line still being written included.</summary>
    [Test]
    public async Task A_block_is_over_once_everything_readable_is_recorded() {
        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..10]));
        using var machine = new HistoryMachine();
        var recorder = await machine.RecordAsync(path);
        var identity = machine.SignedIn;

        machine.SignedIn = null;
        await File.AppendAllTextAsync(path, "{\"half");
        await recorder.StepAsync(final: false, CancellationToken.None);
        await Assert.That(machine.Reported().Single().Reason).IsEqualTo(HistoryBlockReason.SignedOut);

        machine.SignedIn = identity;
        await recorder.StepAsync(final: false, CancellationToken.None);

        await Assert.That(recorder.Blocked).IsNull();
        await Assert.That(machine.Reported()).IsEmpty();
    }

    [Test]
    public async Task A_report_its_recorder_left_behind_goes_when_the_next_one_catches_up() {
        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..10]));
        using var machine = new HistoryMachine();
        var identity = machine.SignedIn;
        await machine.RecordAsync(path);

        machine.SignedIn = null;
        await machine.RecordAsync(path);
        await Assert.That(machine.Reported()).IsNotEmpty();

        machine.SignedIn = identity;
        await machine.RecordAsync(path);

        await Assert.That(machine.Reported()).IsEmpty();
    }

    [Test, RunOn(OS.Linux | OS.MacOS)]
    [Arguments(UnixFileMode.UserRead | UnixFileMode.UserExecute)]
    [Arguments(UnixFileMode.None)]
    public async Task A_report_that_could_not_be_removed_goes_later_on_a_quiet_transcript(UnixFileMode mode) {
        if (OperatingSystem.IsWindows()) return;

        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..10]));
        using var machine = new HistoryMachine();
        var identity = machine.SignedIn;
        var recorder = machine.Recorder(path);
        var reports  = new HistoryLocation(machine.Config.Root).BlockedDirectory;

        machine.SignedIn = null;
        await recorder.StepAsync(final: false, CancellationToken.None);
        machine.SignedIn = identity;
        File.SetUnixFileMode(reports, mode);

        try {
            while (await recorder.StepAsync(final: false, CancellationToken.None)) { }
            await Assert.That(recorder.Blocked).IsNull();
        } finally {
            File.SetUnixFileMode(reports, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await Assert.That(machine.Reported()).IsNotEmpty();
        await recorder.StepAsync(final: false, CancellationToken.None);
        await Assert.That(machine.Reported()).IsEmpty();
    }

    /// <summary>The log is on the disk that filled up.</summary>
    [Test]
    public async Task A_log_that_cannot_be_written_stops_nothing() {
        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex));
        var full = true;

        using var machine = new HistoryMachine();
        machine.Logging = () => { if (full) throw new IOException("no space left"); };
        machine.Through = store => new FaultyHistory(store) { Before = _ => full ? new(HistoryBlockReason.StorageFull, "no space left") : null };

        var recorder = await machine.RecordAsync(path);
        await Assert.That(recorder.Blocked!.Reason).IsEqualTo(HistoryBlockReason.StorageFull);

        full = false;
        while (await recorder.StepAsync(final: true, CancellationToken.None)) { }

        await Assert.That(recorder.Blocked).IsNull();
        await Assert.That(await machine.TextAsync()).IsEquivalentTo(await Whole(), CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_session_disabled_under_its_recorder_ends_it() {
        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..10]));
        using var machine = new HistoryMachine();
        var recorder = await machine.RecordAsync(path);

        await machine.Store().DisableAsync(HistoryMachine.Session, CancellationToken.None);
        await File.AppendAllTextAsync(path, HistoryTranscripts.Text(Codex[10..]));
        await recorder.StepAsync(final: false, CancellationToken.None);
        var next = await machine.RecordAsync(path);

        await Assert.That(recorder.Ended).IsTrue();
        await Assert.That(next.Ended).IsTrue();
        await Assert.That(await machine.EventsAsync()).IsEmpty();
        await Assert.That(machine.Reported()).IsEmpty();
    }

    sealed class Placements : IRowStamper {
        public List<int> Asked   { get; } = [];
        public List<int> Through { get; } = [];

        public Func<bool> Ready { get; set; } = () => true;

        public bool IsReady => Ready();

        public LineStamp? StampFor(int lineNumber, string rawLine) {
            Asked.Add(lineNumber);

            return null;
        }

        public void Acknowledged(int throughLine) => Through.Add(throughLine);
    }

    async Task<List<string>> Whole() {
        using var machine = new HistoryMachine();
        await machine.RecordAsync(Tmp.CreateFile("whole.jsonl", HistoryTranscripts.Text(Codex)));

        return await machine.TextAsync();
    }
}
