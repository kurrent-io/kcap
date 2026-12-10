using System.Reactive.Subjects;
using System.Runtime.CompilerServices;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Ide;

namespace Capacitor.Cli.Tests.Unit.Ide;

public class WhileShownTests {
    /// <summary>A daemon stream that says it subscribed, then stays open until cancelled.</summary>
    sealed class Daemon {
        int _subscriptions;

        public int Subscriptions => Volatile.Read(ref _subscriptions);

        public async IAsyncEnumerable<PermissionStreamEvent> SubscribeAsync([EnumeratorCancellation] CancellationToken ct) {
            Interlocked.Increment(ref _subscriptions);
            yield return new PermissionStreamEvent.Subscribed();
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    [Test]
    public async Task Listens_only_while_an_agent_is_shown_and_ends_when_none_is() {
        using var shown = new BehaviorSubject<bool>(false);
        var daemon = new Daemon();
        await using var events = WhileShown.PermissionEventsAsync(shown, daemon.SubscribeAsync, CancellationToken.None).GetAsyncEnumerator();

        var first = events.MoveNextAsync().AsTask();
        await Task.Delay(50);
        await Assert.That(daemon.Subscriptions).IsEqualTo(0);

        shown.OnNext(true);
        await Assert.That(await first.WithinDeadlineAsync("the subscription once shown")).IsTrue();
        await Assert.That(events.Current).IsTypeOf<PermissionStreamEvent.Subscribed>();

        var next = events.MoveNextAsync().AsTask();
        shown.OnNext(false);
        await Assert.That(await next.WithinDeadlineAsync("the end once hidden")).IsFalse();
    }

    [Test]
    public async Task Cancelling_the_caller_ends_with_cancellation() {
        using var shown = new BehaviorSubject<bool>(true);
        using var cts = new CancellationTokenSource();
        var daemon = new Daemon();
        await using var events = WhileShown.PermissionEventsAsync(shown, daemon.SubscribeAsync, cts.Token).GetAsyncEnumerator(cts.Token);
        await events.MoveNextAsync();

        var next = events.MoveNextAsync().AsTask();
        await cts.CancelAsync();

        await Assert.That(async () => await next.WithinDeadlineAsync("the cancellation")).Throws<OperationCanceledException>();
    }
}
