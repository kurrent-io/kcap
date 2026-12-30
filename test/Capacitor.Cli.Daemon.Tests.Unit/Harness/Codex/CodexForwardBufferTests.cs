using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Harness.Codex;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Codex;

/// <summary>
/// The forward buffer: envelopes are never dropped (they block the emitter when full), and a stall past the
/// timeout fires the terminal fault exactly once.
/// </summary>
public class CodexForwardBufferTests {
    static AcpEventEnvelope Text(string text) => new(Kind: AcpEventKind.AssistantText, Text: text);

    static CodexForwardBuffer New(
            int capacity, TimeSpan stall, Action<TimeSpan>? onStall = null, CancellationToken shutdown = default) =>
        new(capacity, stall, TimeProvider.System, shutdown, onStall ?? (_ => { }));

    [Test]
    public async Task Envelopes_are_delivered_in_order() {
        using var buf = New(8, TimeSpan.FromSeconds(5));
        buf.Emit(Text("a"));
        buf.Emit(Text("b"));
        buf.Emit(Text("c"));
        buf.Complete();

        var texts = new List<string?>();
        await foreach (var e in buf.Reader.ReadAllAsync()) texts.Add(e.Text);
        await Assert.That(string.Join(",", texts)).IsEqualTo("a,b,c");
    }

    [Test]
    public async Task A_full_buffer_blocks_an_emit_until_the_reader_drains() {
        using var buf = New(capacity: 1, TimeSpan.FromSeconds(30));
        buf.Emit(Text("first")); // fills 1/1

        var second = Task.Run(() => buf.Emit(Text("second"))); // blocks: buffer full
        await Task.Delay(100);
        await Assert.That(second.IsCompleted).IsFalse(); // still blocked — never dropped

        var a = await buf.Reader.ReadAsync();             // drain one → frees a slot
        await second;                                     // the blocked emit now completes
        var b = await buf.Reader.ReadAsync();

        await Assert.That(a.Text).IsEqualTo("first");
        await Assert.That(b.Text).IsEqualTo("second");
        await Assert.That(buf.Stalled).IsFalse();
    }

    [Test]
    public async Task A_stall_past_the_timeout_fires_the_fault_once_and_stops_accepting() {
        var stalls = new List<TimeSpan>();
        using var buf = New(capacity: 1, TimeSpan.FromMilliseconds(150), stalls.Add);
        buf.Emit(Text("first")); // fills 1/1; no reader will ever drain

        // This emit blocks (full) and stalls out after the timeout, firing the fault.
        var blocked = Task.Run(() => buf.Emit(Text("stalled")));
        await blocked.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(buf.Stalled).IsTrue();
        await Assert.That(stalls.Count).IsEqualTo(1);

        // Once stalled, further emits are no-ops (the agent is faulting).
        buf.Emit(Text("after"));
        await Assert.That(buf.Reader.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Shutdown_cancelled_wait_and_emit_after_complete_deliver_nothing_and_do_not_throw() {
        using var shutdown = new CancellationTokenSource();
        using var buf = New(1, TimeSpan.FromSeconds(30), shutdown: shutdown.Token);
        buf.Emit(Text("a"));
        var blocked = Task.Run(() => buf.Emit(Text("cancelled")));
        await Task.Delay(50);
        shutdown.Cancel();
        await blocked.WaitAsync(TimeSpan.FromSeconds(5)); // returned, no throw
        buf.Complete();
        buf.Emit(Text("after-complete")); // no throw

        var texts = new List<string?>();
        await foreach (var e in buf.Reader.ReadAllAsync()) texts.Add(e.Text);
        await Assert.That(texts).IsEquivalentTo(new string?[] { "a" }, CollectionOrdering.Matching);
    }
}
