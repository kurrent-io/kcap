using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Core.Tests.Unit.LocalIpc;

public class EndedSocketReadTests {
    static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(1);

    [Test]
    public async Task A_read_left_pending_on_an_ended_stream_is_read_again() {
        var reads = 0;

        var n = await EndedSocketRead.ReadAsync(
            ct => ++reads == 1 ? PendingUntilCancelled(ct) : ValueTask.FromResult(0),
            () => true, Interval, TimeProvider.System, CancellationToken.None
        ).WithinDeadlineAsync("the second read");

        await Assert.That(n).IsEqualTo(0);
        await Assert.That(reads).IsEqualTo(2);
    }

    [Test]
    public async Task Bytes_that_arrive_as_the_read_is_abandoned_are_returned() {
        var reads = 0;

        var n = await EndedSocketRead.ReadAsync(
            ct => {
                reads++;
                var arrived = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                ct.Register(() => arrived.TrySetResult(3));
                return new(arrived.Task);
            },
            () => true, Interval, TimeProvider.System, CancellationToken.None
        ).WithinDeadlineAsync("the abandoned read");

        await Assert.That(n).IsEqualTo(3);
        await Assert.That(reads).IsEqualTo(1);
    }

    [Test]
    public async Task A_read_on_an_open_stream_is_left_pending() {
        var reads   = 0;
        var checks  = 0;
        var arrived = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var n = await EndedSocketRead.ReadAsync(
            ct => { reads++; ct.Register(() => arrived.TrySetCanceled(ct)); return new(arrived.Task); },
            () => { if (++checks == 3) arrived.TrySetResult(5); return false; },
            Interval, TimeProvider.System, CancellationToken.None
        ).WithinDeadlineAsync("the pending read");

        await Assert.That(n).IsEqualTo(5);
        await Assert.That(reads).IsEqualTo(1);
    }

    [Test]
    public async Task The_callers_cancellation_ends_the_read() {
        using var caller = new CancellationTokenSource();
        var read = EndedSocketRead.ReadAsync(PendingUntilCancelled, () => false, Interval, TimeProvider.System, caller.Token).AsTask();

        await caller.CancelAsync();

        await Assert.That(async () => await read.WithinDeadlineAsync("the cancelled read")).Throws<OperationCanceledException>();
    }

    static async ValueTask<int> PendingUntilCancelled(CancellationToken ct) {
        await Task.Delay(Timeout.Infinite, ct);
        return -1;
    }
}
