using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Recording;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Tests.Unit.History;

/// <summary>A recorder that keeps history beside sending: the history needs no server, and the server gets what it would
/// have got without it.</summary>
public class RecorderHistoryTests {
    static readonly string[] Codex = HistoryTranscripts.Lines("codex");

    [TempDir] public required TempDir Tmp { get; init; }

    /// <summary>Neither host makes a final drain that gets past the connect: a watcher makes none for a source that never
    /// registered, and the daemon's fails as its run did.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task History_is_kept_to_the_end_while_the_server_is_never_reached(bool drains) {
        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex[..20]));
        using var machine = new HistoryMachine();
        using var stop    = new CancellationTokenSource();

        using (var recorder = Recorder(machine, path, new FakeRecorderTransport { ConnectHangs = true })) {
            var run = recorder.RunAsync(stop.Token);
            await Recorded(machine, through: 18);

            await File.AppendAllTextAsync(path, HistoryTranscripts.Text(Codex[20..30]));
            await stop.CancelAsync();
            await Assert.That(async () => await run.WithinDeadlineAsync("the run")).Throws<OperationCanceledException>();
        }

        await File.AppendAllTextAsync(path, HistoryTranscripts.Text(Codex[30..]));

        if (drains) {
            using var recorder = Recorder(machine, path, new FakeRecorderTransport { IsConnected = true, ConnectFailures = 1 });
            await Assert.That(async () => await recorder.DrainOnceAsync(CancellationToken.None)).Throws<InvalidOperationException>();
        }

        using var whole = new HistoryMachine();
        await whole.RecordAsync(drains ? path : Tmp.CreateFile("first.jsonl", HistoryTranscripts.Text(Codex[..30])));
        await Assert.That(Recorded(await machine.EventsAsync())).IsEquivalentTo(Recorded(await whole.EventsAsync()), CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task The_server_gets_the_same_with_history_and_without(bool canonical) {
        var dispatch = Guid.NewGuid();
        var path     = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex));

        using var kept = new HistoryMachine();
        using var none = new HistoryMachine();

        var with    = await Sent(kept, history: true);
        var without = await Sent(none, history: false);

        await Assert.That(with).IsEquivalentTo(without, CollectionOrdering.Matching);
        await Assert.That(without.Count).IsGreaterThan(0);
        await Assert.That((await kept.EventsAsync()).Single(e => e.Event.Stamp is not null).Event.Stamp!.DispatchId).IsEqualTo(dispatch);
        await Assert.That(File.Exists(none.Database())).IsFalse();

        async Task<List<string>> Sent(HistoryMachine machine, bool history) {
            var transport = new FakeRecorderTransport { IsConnected = true, SupportsCanonical = canonical };
            using var recorder = Recorder(machine, path, transport, history, new OnePlacement(3, dispatch));
            using var stop     = new CancellationTokenSource();

            var run = recorder.RunAsync(stop.Token);
            await Eventually(() => transport.Batches.Sum(b => b.Lines.Length) + transport.CanonicalBatches.Sum(b => b.Lines.Length) >= Codex.Length);
            await stop.CancelAsync();
            await run.WithinDeadlineAsync("the run");
            await recorder.FinishAsync(CancellationToken.None).WithinDeadlineAsync("the final drain");

            // When an event without a time of its own was received depends on the run.
            return [
                .. transport.Batches.SelectMany(b => b.Lines.Select((line, i) => $"{b.LineNumbers![i]} {line}")),
                .. transport.CanonicalBatches.SelectMany(b => b.Events).Where(e => e.RecordTimestamp is not null).Select(e => JsonSerializer.Serialize(e)),
            ];
        }
    }

    [Test]
    public async Task A_store_that_fails_leaves_sending_alone() {
        var path = Tmp.CreateFile("t.jsonl", HistoryTranscripts.Text(Codex));
        using var machine = new HistoryMachine();
        machine.Through = _ => throw new HistoryException(HistoryBlockReason.StorageUnavailable, "no engine");

        var transport = new FakeRecorderTransport { IsConnected = true };
        using var recorder = Recorder(machine, path, transport);
        using var stop     = new CancellationTokenSource();

        var run = recorder.RunAsync(stop.Token);
        await Eventually(() => transport.Batches.Sum(b => b.Lines.Length) >= Codex.Length && machine.Reported().Count > 0);
        await stop.CancelAsync();
        await run.WithinDeadlineAsync("the run");
        await recorder.FinishAsync(CancellationToken.None).WithinDeadlineAsync("the final drain");

        await Assert.That(transport.DrainCompletes).IsEqualTo(1);
        await Assert.That(machine.Reported().Single().Reason).IsEqualTo(HistoryBlockReason.StorageUnavailable);
    }

    static TranscriptRecorder Recorder(HistoryMachine machine, string path, FakeRecorderTransport transport, bool history = true, IRowStamper? stamper = null) =>
        new(new(HistoryMachine.Session, null, path, "codex", null), transport, stamper ?? new NoStamps(), TimeProvider.System,
            machine.Context(history ? machine.Local(TimeProvider.System) : null));

    static List<string> Recorded(IEnumerable<RecordedEvent> events) =>
        [.. events.Where(e => e.Event.RecordTimestamp is not null).Select(HistoryMachine.Text)];

    static async Task Recorded(HistoryMachine machine, int through) =>
        await EventuallyAsync(async () => File.Exists(machine.Database()) && (await machine.EventsAsync()).Any(e => e.Event.Line >= through));

    static Task Eventually(Func<bool> condition) => EventuallyAsync(() => Task.FromResult(condition()));

    static async Task EventuallyAsync(Func<Task<bool>> condition) {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);

        while (!await condition()) {
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException("the condition never held");

            await Task.Delay(10);
        }
    }

    sealed class OnePlacement(int line, Guid dispatch) : IRowStamper {
        public LineStamp? StampFor(int lineNumber, string rawLine) => lineNumber == line ? new(lineNumber, dispatch, "agent-1", IsLocal: false) : null;

        public void Acknowledged(int throughLine) { }
    }
}
