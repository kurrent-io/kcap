using System.Text;
using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Core.Transcripts;
using Microsoft.Data.Sqlite;
using TUnit.Core.Enums;
using static Capacitor.Cli.Sqlite.Tests.Unit.History.HistoryCommits;

namespace Capacitor.Cli.Sqlite.Tests.Unit.History;

public class SqliteSessionHistoryTests {
    [TempDir]
    public required TempDir Tmp { get; init; }

    string Database => Tmp.PathTo("store", "history.db");

    [Test]
    public async Task a_commit_is_there_for_the_next_process(CancellationToken ct) {
        using (var history = Store(Database)) {
            var opened = (await history.OpenAsync(Root, ct))!;
            var first  = await history.CommitAsync(Root, opened.Through(2, Message(0, "one"), Message(1, "two")), ct);
            await history.CommitAsync(Root, first.Checkpoint!.Through(3, Message(2, "three")), ct);
        }

        using var later = Store(Database);
        var       again = (await later.OpenAsync(Root, ct))!;

        await Assert.That(again.Cursor).IsEqualTo(new SourceCursor(3, 300));
        await Assert.That(again.State["next"]).IsEqualTo("3");
        await Assert.That(again.StateVersion).IsEqualTo(1);
        await Assert.That(again.Generation).IsEqualTo(2);
        await Assert.That((await later.EventsAsync(Root)).Select(e => (e.Position, e.Text()))).IsEquivalentTo([(0, "one"), (1, "two"), (2, "three")]);
        await Assert.That(await later.ReadRangesAsync(Root.SessionId, ct).ToListAsync(ct))
            .IsEquivalentTo([new InputRange("root", 0, 2, 1), new InputRange("root", 2, 3, 2)]);
    }

    /// <summary>Lines that only move the continuation, such as a search waiting for its result.</summary>
    [Test]
    public async Task state_commits_without_an_event(CancellationToken ct) {
        using var history = Store(Database);
        var       opened  = (await history.OpenAsync(Root, ct))!;
        var       result  = await history.CommitAsync(Root, opened.With(1, new() { ["pending"] = "ws_1" }), ct);

        await Assert.That(result.Outcome).IsEqualTo(HistoryCommitOutcome.Committed);

        using var later = Store(Database);
        var       again = (await later.OpenAsync(Root, ct))!;

        await Assert.That(again.State["pending"]).IsEqualTo("ws_1");
        await Assert.That(again.Cursor.NextLine).IsEqualTo(1);
        await Assert.That(await later.EventsAsync(Root)).IsEmpty();
    }

    [Test]
    public async Task a_writer_that_lost_its_source_commits_nothing(CancellationToken ct) {
        using var history = Store(Database);
        using var other   = Store(Database);
        var       stale   = (await history.OpenAsync(Root, ct))!;
        var       taken   = (await other.OpenAsync(Root, ct))!;

        var withEvent = await history.CommitAsync(Root, stale.Through(1, Message(0, "stale")), ct);
        var stateOnly = await history.CommitAsync(Root, stale.Through(1), ct);

        await Assert.That(withEvent.Outcome).IsEqualTo(HistoryCommitOutcome.Superseded);
        await Assert.That(stateOnly.Outcome).IsEqualTo(HistoryCommitOutcome.Superseded);
        await Assert.That(await history.EventsAsync(Root)).IsEmpty();
        await Assert.That(await history.ReloadAsync(Root, stale.Generation, ct)).IsNull();

        var fresh = await other.CommitAsync(Root, taken.Through(1, Message(0, "fresh")), ct);

        await Assert.That(fresh.Outcome).IsEqualTo(HistoryCommitOutcome.Committed);
        await Assert.That((await history.EventsAsync(Root)).Single().Text()).IsEqualTo("fresh");
    }

    /// <summary>Two writers race for the same line over and over, each from a checkpoint it once owned.</summary>
    [Test]
    public async Task a_line_is_consumed_once_whoever_wins(CancellationToken ct) {
        using var one = Store(Database);
        using var two = Store(Database);

        for (var line = 0; line < 20; line++) {
            var a = (await one.OpenAsync(Root, ct))!;
            var b = (await two.OpenAsync(Root, ct))!;

            var results = await Task.WhenAll(
                one.CommitAsync(Root, a.Through(line + 1, Message(line, $"{line}")), ct),
                two.CommitAsync(Root, b.Through(line + 1, Message(line, $"{line}")), ct));

            await Assert.That(results.Select(r => r.Outcome)).IsEquivalentTo([HistoryCommitOutcome.Superseded, HistoryCommitOutcome.Committed]);
        }

        await Assert.That((await one.EventsAsync(Root)).Select(e => e.Event.Line)).IsEquivalentTo(Enumerable.Range(0, 20));
    }

    [Test]
    public async Task the_writer_reads_its_own_checkpoint_again_without_taking_the_source(CancellationToken ct) {
        using var history   = Store(Database);
        var       opened    = (await history.OpenAsync(Root, ct))!;
        var       committed = (await history.CommitAsync(Root, opened.Through(1, Message(0, "one")), ct)).Checkpoint!;
        var       reloaded  = (await history.ReloadAsync(Root, opened.Generation, ct))!;

        await Assert.That(reloaded.Version).IsEqualTo(committed.Version);
        await Assert.That(reloaded.Cursor).IsEqualTo(committed.Cursor);
        await Assert.That((await history.CommitAsync(Root, committed.Through(2), ct)).Outcome).IsEqualTo(HistoryCommitOutcome.Committed);
    }

    [Test]
    public async Task sources_of_one_session_commit_side_by_side(CancellationToken ct) {
        const int lines = 40;

        HistorySource[] sources = [Root, Agent("a1"), Agent("a2"), Agent("a3")];

        await Task.WhenAll(sources.Select(async source => {
            using var history = Store(Database);
            var       last    = (await history.OpenAsync(source, ct))!;

            for (var line = 0; line < lines; line++)
                last = (await history.CommitAsync(source, last.Through(line + 1, Message(line, $"{line}")), ct)).Checkpoint!;
        }));

        using var reader = Store(Database);
        var       events = await reader.EventsAsync(Root);
        var       ranges = await reader.ReadRangesAsync(Root.SessionId, ct).ToListAsync(ct);

        await Assert.That(events.Select(e => e.Position).SequenceEqual(Enumerable.Range(0, sources.Length * lines))).IsTrue();

        foreach (var source in sources) {
            // Every source reuses the same canonical ids, and each keeps its own events in its own order.
            var own = events.Where(e => e.Source == source.Key).ToList();
            await Assert.That(own.Select(e => e.Event.Line).SequenceEqual(Enumerable.Range(0, lines))).IsTrue();

            foreach (var range in ranges.Where(r => r.Source == source.Key))
                await Assert.That(events[range.Position]).Member(e => e.Source, s => s.IsEqualTo(source.Key)).And.Member(e => e.Event.Line, l => l.IsEqualTo(range.ToLine - 1));
        }
    }

    [Test]
    public async Task an_event_seen_again_is_stored_once(CancellationToken ct) {
        using var history = Store(Database);
        var       opened  = (await history.OpenAsync(Root, ct))!;
        var       first   = (await history.CommitAsync(Root, opened.Through(1, Message(0, "same", Id(7))), ct)).Checkpoint!;
        var       again   = await history.CommitAsync(Root, first.Through(3, Message(1, "same", Id(7)), Message(2, "same", Id(7))), ct);

        await Assert.That(again.Outcome).IsEqualTo(HistoryCommitOutcome.Committed);
        await Assert.That(again.Checkpoint!.Position).IsEqualTo(0);
        await Assert.That(await history.EventsAsync(Root)).HasSingleItem();
    }

    [Test]
    public async Task an_event_whose_record_has_no_time_is_the_same_event_at_another_time(CancellationToken ct) {
        using var history = Store(Database);
        var       opened  = (await history.OpenAsync(Root, ct))!;
        var       first   = (await history.CommitAsync(Root, opened.Through(1, Message(0, "same", Id(7), recordedAt: null)), ct)).Checkpoint!;
        var       later   = Message(1, "same", Id(7), recordedAt: null, at: DateTimeOffset.UnixEpoch.AddHours(1));

        await Assert.That((await history.CommitAsync(Root, first.Through(2, later), ct)).Outcome).IsEqualTo(HistoryCommitOutcome.Committed);
        await Assert.That(await history.EventsAsync(Root)).HasSingleItem();
    }

    [Test]
    public async Task an_id_with_other_content_refuses_the_whole_commit(CancellationToken ct) {
        using var history = Store(Database);
        var       opened  = (await history.OpenAsync(Root, ct))!;
        var       first   = (await history.CommitAsync(Root, opened.Through(1, Message(0, "one", Id(7))), ct)).Checkpoint!;
        var       fresh   = Message(1, "new", Id(8)) with {
            Stamp = new(Guid.NewGuid(), "agent", Local: false), Attachments = [new(Id(90), Id(8), 0, "a.png", "image/png", [1])],
        };

        var stored = await history.CommitAsync(Root, first.Through(3, fresh, Message(2, "two", Id(7))), ct);
        var within = await history.CommitAsync(Root, first.Through(3, fresh, Message(2, "two", Id(8))), ct);

        await Assert.That((stored.Outcome, stored.Line)).IsEqualTo((HistoryCommitOutcome.Conflict, (int?)2));
        await Assert.That((within.Outcome, within.Line)).IsEqualTo((HistoryCommitOutcome.Conflict, (int?)2));
        await Assert.That(await history.EventsAsync(Root)).HasSingleItem();
        await Assert.That(Count("%")).IsEqualTo(5);
        await Assert.That((await history.ReloadAsync(Root, opened.Generation, ct))!.Cursor.NextLine).IsEqualTo(1);

        // What the refused commits brought is still there to take.
        await Assert.That((await history.CommitAsync(Root, first.Through(2, fresh), ct)).Outcome).IsEqualTo(HistoryCommitOutcome.Committed);
        await Assert.That((await history.EventsAsync(Root))[1].Event.Stamp).IsEqualTo(fresh.Stamp);
    }

    [Test]
    public async Task a_dispatch_is_credited_to_one_line_of_the_session(CancellationToken ct) {
        using var history  = Store(Database);
        var       dispatch = Guid.NewGuid();
        var       stamp    = new CanonicalBatchStamp(dispatch, "agent", Local: false);
        var       root     = (await history.OpenAsync(Root, ct))!;
        var       agent    = (await history.OpenAsync(Agent("a1"), ct))!;

        await history.CommitAsync(Root, root.Through(1, Message(0, "sent") with { Stamp = stamp }), ct);
        var again = await history.CommitAsync(Agent("a1"), agent.Through(1, Message(0, "sent") with { Stamp = stamp }), ct);

        await Assert.That(again.Outcome).IsEqualTo(HistoryCommitOutcome.DispatchSpent);
        await Assert.That(again.Spent!).IsEquivalentTo([Id(1)]);
        await Assert.That((await history.EventsAsync(Root)).Single().Event.Stamp).IsEqualTo(stamp);
    }

    [Test]
    public async Task the_first_of_two_lines_in_a_commit_has_the_dispatch(CancellationToken ct) {
        using var history = Store(Database);
        var       stamp   = new CanonicalBatchStamp(Guid.NewGuid(), "agent", Local: false);
        var       opened  = (await history.OpenAsync(Root, ct))!;

        var both  = await history.CommitAsync(Root, opened.Through(2, Message(0, "sent") with { Stamp = stamp }, Message(1, "sent") with { Stamp = stamp }), ct);
        var first = await history.CommitAsync(Root, opened.Through(2, Message(0, "sent") with { Stamp = stamp }, Message(1, "sent")), ct);

        await Assert.That(both.Outcome).IsEqualTo(HistoryCommitOutcome.DispatchSpent);
        await Assert.That(both.Spent!).IsEquivalentTo([Id(2)]);
        await Assert.That(first.Outcome).IsEqualTo(HistoryCommitOutcome.Committed);
        await Assert.That((await history.EventsAsync(Root)).Select(e => e.Event.Stamp)).IsEquivalentTo([stamp, null]);
    }

    /// <summary>A projection leaves out the usage of a record that repeats the one before it.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task a_copy_without_its_usage_is_the_same_event(bool sameCommit, CancellationToken ct) {
        using var history = Store(Database);
        var       opened  = (await history.OpenAsync(Root, ct))!;
        var       whole   = Message(0, "said", Id(7)) with { Usage = Json("{\"output_tokens\":5}"), CacheCreationTokens = 12 };
        var       copy    = Message(1, "said", Id(7)) with { RepeatedUsage = new(whole.Usage!.Value, 12) };
        var       other   = whole with { Line = 2, Usage = Json("{\"output_tokens\":6}") };

        var last = sameCommit
            ? await history.CommitAsync(Root, opened.Through(2, whole, copy), ct)
            : await history.CommitAsync(Root, (await history.CommitAsync(Root, opened.Through(1, whole), ct)).Checkpoint!.Through(2, copy), ct);

        await Assert.That(last.Outcome).IsEqualTo(HistoryCommitOutcome.Committed);
        await Assert.That((await history.EventsAsync(Root)).Single().Event.CacheCreationTokens).IsEqualTo(12);
        await Assert.That((await history.CommitAsync(Root, last.Checkpoint!.Through(3, other), ct)).Outcome).IsEqualTo(HistoryCommitOutcome.Conflict);
    }

    /// <summary>The first sighting's own usage was left out, and it still says which later one it agrees with.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task a_usage_left_out_first_still_tells_a_copy_from_a_conflict(bool sameCommit, CancellationToken ct) {
        using var history = Store(Database);
        var       opened  = (await history.OpenAsync(Root, ct))!;
        var       left    = Message(0, "said", Id(7)) with { RepeatedUsage = new(Json("{\"output_tokens\":5}"), null) };
        var       same    = Message(1, "said", Id(7)) with { Usage = Json("{\"output_tokens\": 5}") };
        var       other   = same with { Line = 2, Usage = Json("{\"output_tokens\":6}") };
        var       none    = Message(3, "said", Id(7));

        HistoryCommitResult conflict;

        if (sameCommit) {
            conflict = await history.CommitAsync(Root, opened.Through(3, left, same, other), ct);
        } else {
            var held = (await history.CommitAsync(Root, opened.Through(1, left), ct)).Checkpoint!;
            var next = (await history.CommitAsync(Root, held.Through(2, same), ct)).Checkpoint!;
            conflict = await history.CommitAsync(Root, next.Through(3, other), ct);
            await Assert.That((await history.CommitAsync(Root, next.Through(4, none), ct)).Outcome).IsEqualTo(HistoryCommitOutcome.Conflict);
        }

        await Assert.That((conflict.Outcome, conflict.Line)).IsEqualTo((HistoryCommitOutcome.Conflict, 2));
    }

    /// <summary>A recorder without history took the source, so no version in the store moved.</summary>
    [Test]
    public async Task a_writer_that_lost_its_source_elsewhere_commits_nothing(CancellationToken ct) {
        using var history = Store(Database);
        var       opened  = (await history.OpenAsync(Root, ct))!;

        var refused = await history.CommitAsync(Root, opened.Through(1, Message(0, "late")), static () => false, ct);

        await Assert.That(refused.Outcome).IsEqualTo(HistoryCommitOutcome.Superseded);
        await Assert.That(await history.EventsAsync(Root)).IsEmpty();
        await Assert.That((await history.ReloadAsync(Root, opened.Generation, ct))!.Version).IsEqualTo(opened.Version);
    }

    [Test]
    public async Task an_attachment_with_other_bytes_is_another_event(CancellationToken ct) {
        using var history = Store(Database);
        var       opened  = (await history.OpenAsync(Root, ct))!;
        var       first   = (await history.CommitAsync(Root, opened.Through(1, Pictured(0, 7, 1)), ct)).Checkpoint!;

        var same   = await history.CommitAsync(Root, first.Through(2, Pictured(1, 7, 1)), ct);
        var stored = await history.CommitAsync(Root, same.Checkpoint!.Through(3, Pictured(2, 7, 2)), ct);
        var within = await history.CommitAsync(Root, same.Checkpoint!.Through(4, Pictured(2, 8, 1), Pictured(3, 8, 2)), ct);

        await Assert.That(same.Outcome).IsEqualTo(HistoryCommitOutcome.Committed);
        await Assert.That((stored.Outcome, stored.Line)).IsEqualTo((HistoryCommitOutcome.Conflict, (int?)2));
        await Assert.That((within.Outcome, within.Line)).IsEqualTo((HistoryCommitOutcome.Conflict, (int?)3));

        static CanonicalBatchEvent Pictured(int line, int id, byte content) =>
            Message(line, "look", Id(id)) with { Attachments = [new(Id(id + 90), Id(id), 0, "a.png", "image/png", [content])] };
    }

    /// <summary>The claim moves after a writer looked at the source, and its new holder opens first.</summary>
    [Test]
    public async Task a_late_opening_does_not_take_the_source_back(CancellationToken ct) {
        using var history = Store(Database);
        using var other   = Store(Database);
        var       ours    = true;
        var       asked   = 0;
        var       theirs  = default(SourceCheckpoint);

        var late = await history.OpenAsync(Root, () => {
            asked++;

            if (ours) {
                theirs = Task.Run(() => other.OpenAsync(Root, ct), ct).GetAwaiter().GetResult();
                ours   = false;

                return true;
            }

            return false;
        }, ct);

        await Assert.That(late).IsNull();
        await Assert.That(asked).IsEqualTo(2);
        await Assert.That((await other.CommitAsync(Root, theirs!.Through(1, Message(0, "theirs")), ct)).Outcome).IsEqualTo(HistoryCommitOutcome.Committed);
    }

    /// <summary>A recorder on its way to a session's first opening, which the deletion found nothing of.</summary>
    [Test]
    public async Task a_session_disabled_before_its_first_opening_stays_out(CancellationToken ct) {
        using var history = Store(Database);
        await history.OpenAsync(Root with { SessionId = "ffffffffffffffffffffffffffffffff" }, ct);

        var late = await history.OpenAsync(Root, () => {
            Task.Run(() => history.DisableAsync(Root.SessionId, ct), ct).GetAwaiter().GetResult();

            return true;
        }, ct);

        await Assert.That(late).IsNull();
        await Assert.That(await history.EventsAsync(Root)).IsEmpty();
    }

    [Test]
    public async Task an_event_comes_back_whole(CancellationToken ct) {
        using var history = Store(Database);
        var       opened  = (await history.OpenAsync(Root, ct))!;
        var       usage   = Json("""{"input_tokens":5}""");

        var evt = Message(4, "whole") with {
            CausedBy            = "parent",
            Usage               = usage,
            UsageIsEcho         = true,
            CacheCreationTokens = 12,
            VendorMetadata      = new() { ["flag"] = Json("true") },
            Attachments         = [new(Id(90), Id(5), 0, "a.png", "image/png", [1, 2, 3])],
        };

        await history.CommitAsync(Root, opened.Through(5, evt), ct);
        var back = (await history.EventsAsync(Root)).Single().Event;

        await Assert.That((back.EventId, back.Line, back.Type, back.CausedBy, back.UsageIsEcho, back.CacheCreationTokens, back.RecordTimestamp))
            .IsEqualTo((evt.EventId, 4, evt.Type, "parent", true, 12, evt.RecordTimestamp));
        await Assert.That(back.Payload.GetRawText()).IsEqualTo(evt.Payload.GetRawText());
        await Assert.That(back.Usage!.Value.GetRawText()).IsEqualTo(usage.GetRawText());
        await Assert.That(back.VendorMetadata!["flag"].GetBoolean()).IsTrue();
        await Assert.That(back.Attachments!.Single()).Member(a => a.Id, id => id.IsEqualTo(Id(90))).And.Member(a => a.Data, d => d.IsEquivalentTo(new byte[] { 1, 2, 3 }));
    }

    /// <summary>A state kept in many rows is read back from the last whole one, and what that covers is dropped.</summary>
    [Test]
    public async Task a_large_state_survives_its_snapshots(CancellationToken ct) {
        using var history = Store(Database);
        var       last    = (await history.OpenAsync(Root, ct))!;
        var       state   = new Dictionary<string, string>();

        for (var line = 0; line < 300; line++) {
            state[$"entry-{line}"] = new('x', 2000);
            if (line >= 20) state.Remove($"entry-{line - 20}");
            last = (await history.CommitAsync(Root, last.With(line + 1, new(state)), ct)).Checkpoint!;
        }

        var again = (await history.OpenAsync(Root, ct))!;

        await Assert.That(again.State).IsEquivalentTo(state);
        await Assert.That(Count("source:%")).IsLessThan(100);
    }

    [Test]
    [Arguments("\"next\":\"1\"", "\"next\":\"9\"")]
    [Arguments("\"line\":1", "\"line\":0")]
    [Arguments("\"position\":0", "\"position\":5")]
    public async Task a_damaged_continuation_is_refused_and_left_alone(string was, string now, CancellationToken ct) {
        using (var history = Store(Database)) {
            var opened = (await history.OpenAsync(Root, ct))!;
            await history.CommitAsync(Root, opened.Through(1, Message(0, "one")), ct);
        }

        Execute($"UPDATE eventuous_messages SET json_data = replace(json_data, '{was}', '{now}') WHERE message_type = 'Advanced'");
        var before = Count("%");

        using var later = Store(Database);
        var       error = await Assert.That(async () => await later.OpenAsync(Root, ct)).Throws<HistoryException>();

        await Assert.That(error!.Reason).IsEqualTo(HistoryBlockReason.CheckpointUnusable);
        await Assert.That(Count("%")).IsEqualTo(before);
        await Assert.That(await later.EventsAsync(Root)).HasSingleItem();
    }

    [Test]
    public async Task a_missing_row_of_the_state_is_refused(CancellationToken ct) {
        using var history = Store(Database);
        var       last    = (await history.OpenAsync(Root, ct))!;
        for (var line = 0; line < 3; line++) last = (await history.CommitAsync(Root, last.Through(line + 1), ct)).Checkpoint!;

        Execute("DELETE FROM eventuous_messages WHERE message_type = 'Advanced' AND stream_position = 2");

        var error = await Assert.That(async () => await history.OpenAsync(Root, ct)).Throws<HistoryException>();
        await Assert.That(error!.Reason).IsEqualTo(HistoryBlockReason.CheckpointUnusable);
    }

    [Test]
    public async Task a_full_disk_leaves_the_last_commit_and_recovers(CancellationToken ct) {
        SourceCheckpoint last;
        var              error = default(HistoryException);

        using (var history = Store(Database, maxPages: 60)) {
            last = (await history.OpenAsync(Root, ct))!;

            for (var line = last.Cursor.NextLine; error is null; line++) {
                try {
                    last = (await history.CommitAsync(Root, last.Through(line + 1, Message(line, new('x', 5000))), ct)).Checkpoint!;
                } catch (HistoryException e) {
                    error = e;
                }
            }

            await Assert.That(error.Reason).IsEqualTo(HistoryBlockReason.StorageFull);
            await Assert.That((await history.ReloadAsync(Root, last.Generation, ct))!.Cursor).IsEqualTo(last.Cursor);
            await Assert.That(await history.EventsAsync(Root)).Count().IsEqualTo(last.Cursor.NextLine);
        }

        using var roomier = Store(Database);
        var       next    = last.Cursor.NextLine;
        var       result  = await roomier.CommitAsync(Root, last.Through(next + 1, Message(next, "fits")), ct);

        await Assert.That(result.Outcome).IsEqualTo(HistoryCommitOutcome.Committed);
        await Assert.That((await roomier.EventsAsync(Root)).Select(e => e.Event.Line).SequenceEqual(Enumerable.Range(0, next + 1))).IsTrue();
    }

    [Test]
    public async Task a_file_that_is_not_a_store_is_reported_and_kept(CancellationToken ct) {
        var garbage = new string('z', 8192);
        Tmp.CreateFile(["store", "history.db"], garbage);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Tmp.PathTo("store"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        using var history = Store(Database);
        var       error   = await Assert.That(async () => await history.OpenAsync(Root, ct)).Throws<HistoryException>();

        await Assert.That(error!.Reason).IsEqualTo(HistoryBlockReason.StorageCorrupt);
        await Assert.That(await File.ReadAllTextSharedAsync(Database)).IsEqualTo(garbage);
    }

    [Test]
    public async Task a_store_of_a_newer_kcap_is_refused(CancellationToken ct) {
        using (var history = Store(Database)) await history.OpenAsync(Root, ct);
        Execute("PRAGMA user_version=2");

        using var older = Store(Database);
        var       error = await Assert.That(async () => await older.OpenAsync(Root, ct)).Throws<HistoryException>();

        await Assert.That(error!.Reason).IsEqualTo(HistoryBlockReason.StorageUnavailable);
    }

    [Test]
    public async Task without_an_engine_nothing_is_created(CancellationToken ct) {
        using var history = new Sqlite.History.SqliteSessionHistory(Database, () => throw new DllNotFoundException(), TimeProvider.System, null);
        var       error   = await Assert.That(async () => await history.OpenAsync(Root, ct)).Throws<HistoryException>();

        await Assert.That(error!.Reason).IsEqualTo(HistoryBlockReason.StorageUnavailable);
        await Assert.That(Directory.Exists(Tmp.PathTo("store"))).IsFalse();
    }

    [Test]
    public async Task disabling_deletes_the_session_and_keeps_it_out(CancellationToken ct) {
        const string secret = "what-the-person-took-back";

        using var history = Store(Database);
        var       other   = Root with { SessionId = "ffffffffffffffffffffffffffffffff" };
        var       opened  = (await history.OpenAsync(Root, ct))!;
        var       agent   = (await history.OpenAsync(Agent("a1"), ct))!;
        var       kept    = (await history.OpenAsync(other, ct))!;

        var last = (await history.CommitAsync(Root, opened.With(1, new() { ["said"] = secret }, Message(0, secret)), ct)).Checkpoint!;
        await history.CommitAsync(Agent("a1"), agent.Through(1, Message(0, secret)), ct);
        await history.CommitAsync(other, kept.Through(1, Message(0, "kept")), ct);

        await Assert.That(await history.DisableAsync(Root.SessionId, ct)).IsTrue();

        await Assert.That((await history.CommitAsync(Root, last.Through(2), ct)).Outcome).IsEqualTo(HistoryCommitOutcome.Disabled);
        await Assert.That(await history.OpenAsync(Root, ct)).IsNull();
        await Assert.That(await history.OpenAsync(Agent("a2"), ct)).IsNull();
        await Assert.That(await history.ReloadAsync(Root, opened.Generation, ct)).IsNull();
        await Assert.That(await history.EventsAsync(Root)).IsEmpty();
        await Assert.That((await history.EventsAsync(other)).Single().Text()).IsEqualTo("kept");
        await Assert.That(await history.DisableAsync("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", ct)).IsFalse();

        foreach (var file in Directory.EnumerateFiles(Tmp.PathTo("store")))
            await Assert.That(Bytes(file).AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret))).IsEqualTo(-1).Because(file);
    }

    /// <summary>A snapshot drops the rows it covers while recording, long before anyone disables the session.</summary>
    [Test]
    public async Task what_a_snapshot_dropped_is_gone_after_a_disable(CancellationToken ct) {
        const string secret = "what-an-early-command-printed";

        using var history = Store(Database);
        var       last    = (await history.OpenAsync(Root, ct))!;

        for (var line = 0; line < 60; line++)
            last = (await history.CommitAsync(Root, last.With(line + 1, new() { ["output"] = line < 3 ? secret + line : new($"{line % 10}"[0], 5000) }), ct)).Checkpoint!;

        await Assert.That(Count("source:%")).IsLessThan(61);
        await history.DisableAsync(Root.SessionId, ct);

        foreach (var file in Directory.EnumerateFiles(Tmp.PathTo("store")))
            await Assert.That(Bytes(file).AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret))).IsEqualTo(-1).Because(file);
    }

    [Test, RunOn(OS.Linux | OS.MacOS)]
    public async Task nobody_else_can_read_the_store(CancellationToken ct) {
        using var history = Store(Database);
        await history.OpenAsync(Root, ct);

        const UnixFileMode others = ~(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        if (OperatingSystem.IsWindows()) return;

        await Assert.That(File.GetUnixFileMode(Tmp.PathTo("store")) & others).IsEqualTo(UnixFileMode.None);

        foreach (var file in Directory.EnumerateFiles(Tmp.PathTo("store")))
            await Assert.That(File.GetUnixFileMode(file) & others).IsEqualTo(UnixFileMode.None).Because(file);
    }

    static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    static byte[] Bytes(string path) {
        using var file   = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        file.CopyTo(buffer);

        return buffer.ToArray();
    }

    long Count(string streams) => Query(
        "SELECT count(*) FROM eventuous_messages m INNER JOIN eventuous_streams s ON s.stream_id = m.stream_id WHERE s.stream_name LIKE @name", streams);

    void Execute(string sql) => Query(sql, "");

    long Query(string sql, string name) {
        using var connection = new SqliteConnection($"Data Source={Database};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@name", name);

        return command.ExecuteScalar() as long? ?? 0;
    }
}
