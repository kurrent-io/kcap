using System.Threading.Channels;
using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Recording;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

public class TranscriptRedactionStageTests {
    const string Token = "ghp_0123456789abcdefghij";

    static AcpEventEnvelope Text(string text, bool ephemeral = false) =>
        new(Kind: AcpEventKind.AssistantText, Text: text, Ephemeral: ephemeral, ItemId: ephemeral ? "i1" : null);

    static ChannelReader<AcpEventEnvelope> Source(params AcpEventEnvelope[] envelopes) {
        var channel = Channel.CreateUnbounded<AcpEventEnvelope>();
        foreach (var e in envelopes) channel.Writer.TryWrite(e);
        channel.Writer.Complete();
        return channel.Reader;
    }

    static Task<List<string?>> ReadAll(ChannelReader<AcpEventEnvelope> reader) =>
        Collect(reader).WithinDeadlineAsync("the stage's output to complete");

    static async Task<List<string?>> Collect(ChannelReader<AcpEventEnvelope> reader) {
        var texts = new List<string?>();
        await foreach (var e in reader.ReadAllAsync()) texts.Add(e.Text);
        return texts;
    }

    static async Task<List<string?>> Journaled(TranscriptJournal journal) {
        await journal.CompleteAsync();
        return JournalFiles.ReadLines(journal.Path).Skip(1).Select(l => { EnvelopeJournalFormat.TryRead(l, out var e); return e.Text; }).ToList();
    }

    static AcpEventEnvelope Quit() => new(Kind: AcpEventKind.UserMessage, Text: "/quit");

    static TranscriptJournal OpenJournal(TempDir tmp) {
        var journal = TranscriptJournal.ForAgent(tmp.Path, "agent-1", NullLogger.Instance, TimeProvider.System);
        journal.Open("/w", null);
        return journal;
    }

    [Test]
    public async Task Journal_and_forwarder_receive_the_same_redacted_envelopes_in_order() {
        using var tmp = new TempDir();
        var journal = OpenJournal(tmp);
        var stage = new TranscriptRedactionStage(
            Source(Text("first"), Text($"push with {Token}"), Text("last")), lossless: false, journal, NullLogger.Instance, TimeProvider.System);

        var forwarded = await ReadAll(stage.Envelopes);
        await stage.Completion.WithinDeadlineAsync("the stage to finish");
        var journaled = await Journaled(journal);

        await Assert.That(forwarded).IsEquivalentTo(journaled, CollectionOrdering.Matching);
        await Assert.That(forwarded.Count).IsEqualTo(3);
        await Assert.That(forwarded[0]).IsEqualTo("first");
        await Assert.That(forwarded[1]).DoesNotContain(Token);
        await Assert.That(forwarded[2]).IsEqualTo("last");
    }

    [Test]
    public async Task A_held_envelope_holds_everything_behind_it_until_a_retry_redacts_it() {
        var time     = new FakeTimeProvider();
        var attempts = 0;
        var firstTry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stage = new TranscriptRedactionStage(
            Source(Text("slow"), Text("next")), lossless: false, journal: null, NullLogger.Instance, time,
            redact: (e, _) => {
                if (e.Text != "slow") return e;
                if (Interlocked.Increment(ref attempts) > 1) return e;
                firstTry.TrySetResult();
                return null;
            });

        await firstTry.Task.WithinDeadlineAsync("the first redaction attempt");
        await Task.Delay(50);
        await Assert.That(stage.Envelopes.TryPeek(out _)).IsFalse().Because("nothing may overtake a held envelope");

        await BoundedWait.UntilAsync(() => {
            time.Advance(TimeSpan.FromSeconds(1));
            return Volatile.Read(ref attempts) >= 2;
        }, "the retry of the held envelope");

        await Assert.That(await ReadAll(stage.Envelopes)).IsEquivalentTo(new string?[] { "slow", "next" }, CollectionOrdering.Matching);
    }

    /// <summary>The stage stops holding before the forwarder's final drain, so its output is still read and the
    /// stage completes without being drained.</summary>
    [Test]
    public async Task A_held_envelope_is_withheld_once_the_stage_stops_holding() {
        var firstTry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stage = new TranscriptRedactionStage(
            Source(Text($"never redacted {Token}"), Text("next")), lossless: true, journal: null, NullLogger.Instance, new FakeTimeProvider(),
            redact: (e, _) => {
                if (e.Text == "next") return e;
                firstTry.TrySetResult();
                return null;
            });

        await firstTry.Task.WithinDeadlineAsync("the first redaction attempt");
        stage.StopHolding();

        await Assert.That(await ReadAll(stage.Envelopes)).IsEquivalentTo(new string?[] { SecretRedactor.RedactedMarker, "next" }, CollectionOrdering.Matching);
    }

    /// <summary>The gap covers the envelope in flight, the one behind it, and one the runtime evicted during the hold.</summary>
    [Test]
    public async Task A_drain_that_runs_out_of_grace_leaves_a_gap_note_and_records_nothing_later() {
        using var tmp = new TempDir();
        var journal  = OpenJournal(tmp);
        var entered  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var evicted  = 0;
        var stage = new TranscriptRedactionStage(
            Source(Text("recorded"), Text("stuck"), Text("behind")), lossless: false, journal, NullLogger.Instance, TimeProvider.System,
            droppedUpstream: () => Volatile.Read(ref evicted),
            redact: (e, _) => {
                if (e.Text != "stuck") return e;
                entered.TrySetResult();
                release.Wait();
                return e;
            });

        await entered.Task.WithinDeadlineAsync("the redaction that will not finish");
        Volatile.Write(ref evicted, 1);
        await Assert.That(await stage.DrainAsync(TimeSpan.FromMilliseconds(50))).IsFalse();
        var journaled = await Journaled(journal);
        release.Set();
        await stage.Completion.WithinDeadlineAsync("the stage to finish once the redaction returns");

        await Assert.That(journaled).IsEquivalentTo(new string?[] { "recorded", "3 envelopes were not recorded to this journal" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Canonical_envelopes_the_runtime_dropped_are_a_gap_in_the_journal() {
        using var tmp = new TempDir();
        var journal = OpenJournal(tmp);
        var stage = new TranscriptRedactionStage(
            Source(Text("survivor")), lossless: false, journal, NullLogger.Instance, TimeProvider.System, droppedUpstream: () => 3);

        await stage.Completion.WithinDeadlineAsync("the stage to finish");

        await Assert.That(await Journaled(journal)).IsEquivalentTo(
            new string?[] { "3 envelopes were not recorded to this journal", "survivor" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task An_ephemeral_that_runs_out_of_time_is_dropped_rather_than_held() {
        var stage = new TranscriptRedactionStage(
            Source(Text("partial", ephemeral: true), Text("done")), lossless: false, journal: null, NullLogger.Instance, new FakeTimeProvider(),
            redact: (e, _) => e.Ephemeral ? null : e);

        await Assert.That(await ReadAll(stage.Envelopes)).IsEquivalentTo(new string?[] { "done" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task An_ephemeral_the_forwarder_would_discard_is_never_redacted() {
        var redacted = new List<string?>();
        var stage = new TranscriptRedactionStage(
            Source(Text("old", ephemeral: true), Text("newer", ephemeral: true)), lossless: false, journal: null, NullLogger.Instance, TimeProvider.System,
            redact: (e, _) => {
                lock (redacted) redacted.Add(e.Text);
                return e;
            });

        await Assert.That(await ReadAll(stage.Envelopes)).IsEquivalentTo(new string?[] { "newer" }, CollectionOrdering.Matching);
        await Assert.That(redacted).IsEquivalentTo(new string?[] { "newer" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task An_envelope_evicted_from_a_full_forwarder_channel_is_still_journaled() {
        using var tmp = new TempDir();
        var journal = OpenJournal(tmp);
        var stage = new TranscriptRedactionStage(
            Source(Text("a"), Text("b"), Text("c")), lossless: false, journal, NullLogger.Instance, TimeProvider.System, capacity: 1);

        await stage.Completion.WithinDeadlineAsync("the stage to finish");

        await Assert.That(await ReadAll(stage.Envelopes)).IsEquivalentTo(new string?[] { "c" }, CollectionOrdering.Matching);
        await Assert.That(await Journaled(journal)).IsEquivalentTo(new string?[] { "a", "b", "c" }, CollectionOrdering.Matching);
    }

    /// <summary>The stage reads everything the source holds at once, so the source is written only after the stage
    /// has taken <c>a</c>: <c>b</c> then waits for room behind it, and <c>c</c> stays in the source.</summary>
    [Test]
    public async Task A_lossless_stage_stops_reading_its_source_while_the_forwarder_is_full_and_still_drains() {
        var source = Channel.CreateUnbounded<AcpEventEnvelope>();
        var stage  = new TranscriptRedactionStage(source.Reader, lossless: true, journal: null, NullLogger.Instance, TimeProvider.System, capacity: 1);

        source.Writer.TryWrite(Text("a"));
        await BoundedWait.UntilAsync(() => stage.Envelopes.Count == 1, "a to reach the forwarder's channel");
        source.Writer.TryWrite(Text("b"));
        await BoundedWait.UntilAsync(() => source.Reader.Count == 0, "the stage to take b");
        source.Writer.TryWrite(Text("c"));
        await Task.Delay(50);

        await Assert.That(source.Reader.Count).IsEqualTo(1).Because("the stage holds b while a fills the forwarder's channel");
        await Assert.That((await stage.Envelopes.ReadAsync().WithinDeadlineAsync("a")).Text).IsEqualTo("a");

        source.Writer.Complete();
        await Assert.That(await stage.DrainAsync(BoundedWait.Deadline)).IsTrue();
    }

    /// <summary>Lossless with room for one: a stage waiting for a reader would stop at <c>b</c> and record nothing
    /// after it.</summary>
    [Test]
    public async Task A_stage_with_no_forwarder_records_everything_and_hands_nothing_on() {
        using var tmp = new TempDir();
        var journal = OpenJournal(tmp);
        var source  = Channel.CreateUnbounded<AcpEventEnvelope>();
        var stage   = new TranscriptRedactionStage(source.Reader, lossless: true, journal, NullLogger.Instance, TimeProvider.System, capacity: 1);

        stage.NoForwarder();
        foreach (var text in new[] { "a", "b", "c" }) source.Writer.TryWrite(Text(text));
        source.Writer.Complete();

        await stage.Completion.WithinDeadlineAsync("the stage to finish");
        await Assert.That(stage.Envelopes.TryPeek(out _)).IsFalse();
        await Assert.That(await Journaled(journal)).IsEquivalentTo(new string?[] { "a", "b", "c" }, CollectionOrdering.Matching);
    }

    /// <summary>The quit comes while <c>held</c> is held and before the runtime writes <c>after</c>, so it is recorded
    /// between the two. <c>held</c> never redacts, so it is withheld once the stage stops holding.</summary>
    [Test]
    public async Task A_local_envelope_is_recorded_behind_what_the_runtime_wrote_before_it() {
        using var tmp = new TempDir();
        var journal  = OpenJournal(tmp);
        var source   = Channel.CreateUnbounded<AcpEventEnvelope>();
        var firstTry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stage = new TranscriptRedactionStage(source.Reader, lossless: false, journal, NullLogger.Instance, new FakeTimeProvider(),
            redact: (e, _) => {
                if (e.Text != "held") return e;
                firstTry.TrySetResult();
                return null;
            });

        source.Writer.TryWrite(Text("held"));
        await firstTry.Task.WithinDeadlineAsync("the first redaction attempt");
        stage.RecordLocal(Quit());
        source.Writer.TryWrite(Text("after"));
        source.Writer.Complete();
        stage.StopHolding();

        await stage.Completion.WithinDeadlineAsync("the stage to finish");
        await Assert.That(await Journaled(journal)).IsEquivalentTo(new string?[] { SecretRedactor.RedactedMarker, "/quit", "after" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_local_envelope_with_nothing_ahead_of_it_is_recorded_while_the_runtime_runs_on() {
        using var tmp = new TempDir();
        var journal = OpenJournal(tmp);
        var source  = Channel.CreateUnbounded<AcpEventEnvelope>();
        var stage   = new TranscriptRedactionStage(source.Reader, lossless: false, journal, NullLogger.Instance, TimeProvider.System);

        source.Writer.TryWrite(Text("a"));
        await BoundedWait.UntilAsync(() => stage.Envelopes.Count == 1, "a to be handed on");
        stage.RecordLocal(Quit());

        await BoundedWait.UntilAsync(() => JournalFiles.ReadText(journal.Path).Contains("/quit", StringComparison.Ordinal), "the quit to reach the journal");
        source.Writer.Complete();
        await stage.Completion.WithinDeadlineAsync("the stage to finish");
        await Assert.That(await Journaled(journal)).IsEquivalentTo(new string?[] { "a", "/quit" }, CollectionOrdering.Matching);
    }
}
