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
    static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    static AcpEventEnvelope Text(string text, bool ephemeral = false) =>
        new(Kind: AcpEventKind.AssistantText, Text: text, Ephemeral: ephemeral, ItemId: ephemeral ? "i1" : null);

    static ChannelReader<AcpEventEnvelope> Source(params AcpEventEnvelope[] envelopes) {
        var channel = Channel.CreateUnbounded<AcpEventEnvelope>();
        foreach (var e in envelopes) channel.Writer.TryWrite(e);
        channel.Writer.Complete();
        return channel.Reader;
    }

    static async Task<List<string?>> ReadAll(ChannelReader<AcpEventEnvelope> reader) {
        var texts = new List<string?>();
        using var cts = new CancellationTokenSource(Guard);
        await foreach (var e in reader.ReadAllAsync(cts.Token)) texts.Add(e.Text);
        return texts;
    }

    static async Task<List<string?>> Journaled(TranscriptJournal journal) {
        await journal.CompleteAsync();
        return JournalFiles.ReadLines(journal.Path).Skip(1).Select(l => { EnvelopeJournalFormat.TryRead(l, out var e); return e.Text; }).ToList();
    }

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
        await stage.Completion.WaitAsync(Guard);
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

        await firstTry.Task.WaitAsync(Guard);
        await Task.Delay(50);
        await Assert.That(stage.Envelopes.TryPeek(out _)).IsFalse().Because("nothing may overtake a held envelope");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref attempts) < 2 && sw.Elapsed < Guard) {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10);
        }

        await Assert.That(await ReadAll(stage.Envelopes)).IsEquivalentTo(new string?[] { "slow", "next" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_held_envelope_is_withheld_once_the_stage_drains() {
        var firstTry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stage = new TranscriptRedactionStage(
            Source(Text($"never redacted {Token}")), lossless: false, journal: null, NullLogger.Instance, new FakeTimeProvider(),
            redact: (_, _) => {
                firstTry.TrySetResult();
                return null;
            });

        await firstTry.Task.WaitAsync(Guard);
        await Assert.That(await stage.DrainAsync(Guard)).IsTrue();

        await Assert.That(await ReadAll(stage.Envelopes)).IsEquivalentTo(new string?[] { SecretRedactor.RedactedMarker }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task An_ephemeral_that_runs_out_of_time_is_dropped_rather_than_held() {
        var stage = new TranscriptRedactionStage(
            Source(Text("partial", ephemeral: true), Text("done")), lossless: false, journal: null, NullLogger.Instance, new FakeTimeProvider(),
            redact: (e, _) => e.Ephemeral ? null : e);

        await Assert.That(await ReadAll(stage.Envelopes)).IsEquivalentTo(new string?[] { "done" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task An_envelope_evicted_from_a_full_forwarder_channel_is_still_journaled() {
        using var tmp = new TempDir();
        var journal = OpenJournal(tmp);
        var stage = new TranscriptRedactionStage(
            Source(Text("a"), Text("b"), Text("c")), lossless: false, journal, NullLogger.Instance, TimeProvider.System, capacity: 1);

        await stage.Completion.WaitAsync(Guard);

        await Assert.That(await ReadAll(stage.Envelopes)).IsEquivalentTo(new string?[] { "c" }, CollectionOrdering.Matching);
        await Assert.That(await Journaled(journal)).IsEquivalentTo(new string?[] { "a", "b", "c" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_lossless_stage_stops_reading_its_source_while_the_forwarder_is_full_and_still_drains() {
        var source = Channel.CreateUnbounded<AcpEventEnvelope>();
        foreach (var t in new[] { "a", "b", "c" }) source.Writer.TryWrite(Text(t));
        var stage = new TranscriptRedactionStage(source.Reader, lossless: true, journal: null, NullLogger.Instance, TimeProvider.System, capacity: 1);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (source.Reader.Count > 1 && sw.Elapsed < Guard) await Task.Delay(10);
        await Task.Delay(50);

        await Assert.That(source.Reader.Count).IsEqualTo(1).Because("the stage holds b while a fills the forwarder's channel");
        await Assert.That((await stage.Envelopes.ReadAsync().AsTask().WaitAsync(Guard)).Text).IsEqualTo("a");

        source.Writer.Complete();
        await Assert.That(await stage.DrainAsync(Guard)).IsTrue();
    }
}
