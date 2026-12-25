using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Core.Transcripts;
using Capacitor.Cli.Recording;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Tests.Unit.History;

/// <summary>However a recording is cut up, by restarts, by the size of its transactions, or by commits whose outcome was
/// lost, it comes out as one that nothing interrupted.</summary>
public class HistoryResumeTests {
    [TempDir] public required TempDir Tmp { get; init; }

    [Test]
    [Arguments("codex", 1)]
    [Arguments("codex", 4)]
    [Arguments("claude", 1)]
    [Arguments("claude", 3)]
    [Arguments("opencode", 1)]
    [Arguments("opencode", 4)]
    public async Task A_new_recorder_for_every_transaction_records_the_same(string vendor, int lines) {
        var path     = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(HistoryTranscripts.Lines(vendor)));
        var expected = await Uninterrupted(path, vendor);

        using var machine = new HistoryMachine();
        machine.Reader = new() { MaxLines = lines };
        var steps = 0;

        while (await machine.Recorder(path, vendor).StepAsync(final: true, CancellationToken.None)) steps++;

        await Assert.That(steps).IsGreaterThanOrEqualTo(HistoryTranscripts.Lines(vendor).Length / lines - 1);
        await Assert.That(await machine.TextAsync()).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    /// <summary>The projection leaves out the second one's usage, as it repeats the record before it.</summary>
    [Test]
    [Arguments(1)]
    [Arguments(100)]
    public async Task A_record_written_twice_in_a_row_is_recorded_once(int lines) {
        var record = HistoryTranscripts.Lines("claude").First(line => line.Contains("\"usage\"", StringComparison.Ordinal));

        using var once  = new HistoryMachine();
        using var twice = new HistoryMachine();
        twice.Reader = new() { MaxLines = lines };

        await once.RecordAsync(Tmp.CreateFile("once.jsonl", HistoryTranscripts.Text([record])), "claude");
        var recorder = await twice.RecordAsync(Tmp.CreateFile("twice.jsonl", HistoryTranscripts.Text([record, record])), "claude");

        await Assert.That(recorder.Blocked).IsNull();
        await Assert.That((await once.EventsAsync()).Any(e => e.Event.Usage is not null)).IsTrue();
        await Assert.That(await twice.TextAsync()).IsEquivalentTo(await once.TextAsync(), CollectionOrdering.Matching);
    }

    /// <summary>The transcript grows by a few bytes at a time, so most restarts find a line half written.</summary>
    [Test]
    [Arguments("codex")]
    [Arguments("claude")]
    public async Task A_transcript_found_half_written_records_the_same(string vendor) {
        var text     = HistoryTranscripts.Text(HistoryTranscripts.Lines(vendor));
        var expected = await Uninterrupted(Tmp.CreateFile("whole.jsonl", text), vendor);
        var path     = Tmp.CreateFile("t.jsonl");

        using var machine = new HistoryMachine();

        for (var at = 0; at < text.Length; at += 701) {
            await File.AppendAllTextAsync(path, text[at..Math.Min(text.Length, at + 701)]);
            await machine.Recorder(path, vendor).StepAsync(final: false, CancellationToken.None);
        }

        await Assert.That(await machine.TextAsync()).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    /// <summary>Codex reports a search's id on the record before the one that needs it, and nowhere else.</summary>
    [Test]
    public async Task A_search_id_waiting_at_a_restart_goes_to_the_record_after_it() {
        var path = Tmp.CreateFile("t.jsonl", """{"timestamp":"2026-09-04T09:00:32.000Z","type":"event_msg","payload":{"type":"web_search_end","call_id":"ws_1","query":"q"}}""" + "\n");

        using var machine = new HistoryMachine();
        await machine.RecordAsync(path);
        var before = await machine.EventsAsync();

        await File.AppendAllTextAsync(path, """{"timestamp":"2026-09-04T09:00:33.000Z","type":"response_item","payload":{"type":"web_search_call","status":"completed","action":{"type":"search","query":"q"}}}""" + "\n");
        await machine.RecordAsync(path);
        var after = (await machine.EventsAsync())[before.Count..];

        await Assert.That(before).IsEmpty();
        await Assert.That(after.Select(e => e.Event.Type)).IsEquivalentTo([CanonicalEventTypes.AssistantToolCallsGenerated, CanonicalEventTypes.ToolResultReceived], CollectionOrdering.Matching);
        foreach (var e in after) await Assert.That(e.Event.Payload.GetRawText()).Contains("\"ws_1\"");
    }

    /// <summary>A commit that landed and one that did not look the same to a writer that got no answer.</summary>
    [Test]
    [Arguments("codex")]
    [Arguments("claude")]
    public async Task A_commit_with_no_answer_is_neither_lost_nor_repeated(string vendor) {
        var path     = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(HistoryTranscripts.Lines(vendor)));
        var expected = await Uninterrupted(path, vendor);

        using var machine = new HistoryMachine();
        machine.Reader = new() { MaxLines = 2 };
        var attempts = 0;

        machine.Through = store => new FaultyHistory(store) {
            Before = _ => attempts++ % 3 == 0 ? Failed() : null,
            After  = _ => attempts % 3 == 2 ? Failed() : null,
        };

        var recorder = machine.Recorder(path, vendor);
        for (var i = 0; i < 4 * HistoryTranscripts.Lines(vendor).Length; i++) await recorder.StepAsync(final: true, CancellationToken.None);

        await Assert.That(attempts).IsGreaterThan(HistoryTranscripts.Lines(vendor).Length / 2);
        await Assert.That(recorder.Blocked).IsNull();
        await Assert.That(await machine.TextAsync()).IsEquivalentTo(expected, CollectionOrdering.Matching);

        static HistoryException Failed() => new(HistoryBlockReason.StorageUnavailable, "no answer");
    }

    [Test]
    public async Task A_recorder_that_lost_its_source_records_nothing_more() {
        var lines    = HistoryTranscripts.Lines("codex");
        var path     = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(lines));
        var expected = await Uninterrupted(path, "codex");

        using var machine = new HistoryMachine();
        machine.Reader = new() { MaxLines = 5 };

        var stale = machine.Recorder(path);
        await stale.StepAsync(final: true, CancellationToken.None);

        var taker = machine.Recorder(path);
        await taker.StepAsync(final: true, CancellationToken.None);

        await stale.StepAsync(final: true, CancellationToken.None);
        await Assert.That(stale.Ended).IsTrue();

        while (await taker.StepAsync(final: true, CancellationToken.None)) { }

        await Assert.That(await machine.TextAsync()).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    /// <summary>Whoever places rows can offer the same dispatch to a second line once the process that matched it is gone.</summary>
    [Test]
    public async Task A_dispatch_is_matched_once_across_a_takeover() {
        var dispatch = Guid.NewGuid();
        var path     = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(HistoryTranscripts.Lines("codex")));

        using var machine = new HistoryMachine();
        machine.Reader = new() { MaxLines = 10 };

        var first = machine.Recorder(path, stamper: new(new OneDispatch(3, dispatch)));
        await first.StepAsync(final: true, CancellationToken.None);

        var second = machine.Recorder(path, stamper: new(new OneDispatch(16, dispatch)));
        while (await second.StepAsync(final: true, CancellationToken.None)) { }

        var stamps = (await machine.EventsAsync()).Where(e => e.Event.Stamp is not null).ToDictionary(e => e.Event.Line, e => e.Event.Stamp!);

        // The second is a message nothing accounts for, which is not the same as one nobody was asked about.
        await Assert.That(stamps.Keys).IsEquivalentTo([3, 16]);
        await Assert.That(stamps[3].DispatchId).IsEqualTo(dispatch);
        await Assert.That(stamps[16]).IsEqualTo(new(null, null, Local: false, Unplaced: true));
    }

    [Test]
    public async Task Sources_recorded_at_once_each_keep_their_own_order_and_state() {
        var sources = new (string Path, string Vendor, string? Agent)[] {
            (Tmp.CreateFile("root.jsonl", HistoryTranscripts.Text(HistoryTranscripts.Lines("codex"))), "codex", null),
            (Tmp.CreateFile("one.jsonl", HistoryTranscripts.Text(HistoryTranscripts.Lines("codex"))), "codex", "one"),
            (Tmp.CreateFile("two.jsonl", HistoryTranscripts.Text(HistoryTranscripts.Lines("codex").Reverse())), "codex", "two"),
        };

        using var machine = new HistoryMachine();
        machine.Reader = new() { MaxLines = 1 };
        var recorders = sources.Select(s => machine.Recorder(s.Path, s.Vendor, s.Agent)).ToArray();

        await Parallel.ForEachAsync(recorders, async (recorder, ct) => {
            while (await recorder.StepAsync(final: true, ct)) { }
        });

        var together = await machine.EventsAsync();
        await Assert.That(together.Select(e => e.Position)).IsEquivalentTo(Enumerable.Range(0, together.Count), CollectionOrdering.Matching);

        foreach (var (path, vendor, agent) in sources) {
            using var alone = new HistoryMachine();
            await alone.RecordAsync(path, vendor, agent);

            var key = agent is null ? "root" : $"agent:{agent}";
            await Assert.That(together.Where(e => e.Source == key).Select(e => JsonSerializer.Serialize(e.Event)))
                .IsEquivalentTo((await alone.EventsAsync()).Select(e => JsonSerializer.Serialize(e.Event)), CollectionOrdering.Matching);
        }
    }

    /// <summary>History keeps a usage or a late detail as an event of its own. Applied to the events they name, they give
    /// what the batches the server takes say, with the same ids.</summary>
    [Test]
    [Arguments("codex")]
    [Arguments("claude")]
    [Arguments("opencode")]
    public async Task History_says_what_a_canonical_batch_says(string vendor) {
        var lines = HistoryTranscripts.Lines(vendor);
        var path  = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(lines));

        using var machine = new HistoryMachine();
        await machine.RecordAsync(path, vendor);

        var assembler = new CanonicalBatchAssembler(TranscriptProjection.For(vendor)!, TranscriptSignals.For(vendor)!, HistoryMachine.Session, null, vendor);
        var batch     = assembler.Assemble(new() {
            SessionId = HistoryMachine.Session, Vendor = vendor, Lines = lines, LineNumbers = [.. Enumerable.Range(0, lines.Length)],
        }, null, machine.Time.GetUtcNow());

        await Assert.That(Folded(await machine.EventsAsync()).Select(Plain)).IsEquivalentTo(batch.Events.Select(Plain), CollectionOrdering.Matching);

        static string Plain(CanonicalBatchEvent e) => JsonSerializer.Serialize(e);
    }

    static async Task<List<string>> Uninterrupted(string path, string vendor) {
        using var machine  = new HistoryMachine();
        var       recorder = await machine.RecordAsync(path, vendor);
        await Assert.That(recorder.Blocked).IsNull();

        return await machine.TextAsync();
    }

    static List<CanonicalBatchEvent> Folded(IEnumerable<RecordedEvent> recorded) {
        List<CanonicalBatchEvent> events = [];

        foreach (var e in recorded.Select(r => r.Event)) {
            switch (e.Type) {
                case CanonicalEventTypes.UsageApplied:
                    foreach (var target in e.Payload.GetProperty("targets").EnumerateArray()) {
                        Change(target, named => {
                            var usage  = JsonNode.Parse(e.Payload.GetProperty("usage").GetRawText())!.AsObject();
                            var counts = usage["additional_counts"]?.AsObject();
                            long? written = counts?["cache_creation_input_tokens"] is { } count ? (long)(double)count : null;
                            counts?.Remove("cache_creation_input_tokens");
                            if (counts is { Count: 0 }) usage.Remove("additional_counts");

                            return named with {
                                Usage       = JsonSerializer.SerializeToElement(usage),
                                UsageIsEcho = target.TryGetProperty("is_echo", out var echo) && echo.GetBoolean(),
                                CacheCreationTokens = written is > 0 ? written : named.CacheCreationTokens,
                            };
                        });
                    }

                    break;

                case "ToolResultAmended" or "LocalEventAmended":
                    Change(e.Payload, named => {
                        var payload    = JsonNode.Parse(named.Payload.GetRawText())!.AsObject();
                        var extensions = payload["extensions"]?.AsObject() ?? [];
                        payload["extensions"] = extensions;

                        foreach (var (slug, fields) in JsonNode.Parse(e.Payload.GetProperty("extensions").GetRawText())!.AsObject()) {
                            if (extensions[slug] is not JsonObject own) extensions[slug] = own = [];
                            foreach (var (name, value) in fields!.AsObject()) own[name] = value?.DeepClone();
                        }

                        return named with { Payload = JsonSerializer.SerializeToElement(payload) };
                    });

                    break;

                case "LocalTitleSeen" or "LocalTurnEnded" or "LocalCaptureLost":
                    break;

                default:
                    events.Add(e);
                    break;
            }
        }

        return events;

        // Claude writes one record as several lines, and the last of an id is the one a batch changes.
        void Change(JsonElement target, Func<CanonicalBatchEvent, CanonicalBatchEvent> change) {
            var id    = Guid.Parse(target.GetProperty(target.TryGetProperty("target_event_id", out _) ? "target_event_id" : "event_id").GetString()!);
            var index = events.FindLastIndex(e => e.EventId == id);
            if (index >= 0) events[index] = change(events[index]);
        }
    }

    sealed class OneDispatch(int line, Guid dispatch) : IRowStamper {
        public LineStamp? StampFor(int lineNumber, string rawLine) =>
            lineNumber == line ? new(lineNumber, dispatch, "agent-1", IsLocal: false) : null;

        public void Acknowledged(int throughLine) { }
    }
}
