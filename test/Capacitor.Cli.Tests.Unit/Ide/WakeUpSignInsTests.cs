using System.Reactive.Subjects;
using Capacitor.Cli.Ide;
using Capacitor.Client;

namespace Capacitor.Cli.Tests.Unit.Ide;

public class WakeUpSignInsTests {
    static (Subject<ServerLaneStatus> Lane, List<int> Signals, Func<int> Invalidations) Watch() {
        var lane = new Subject<ServerLaneStatus>();
        var signals = new List<int>();
        var invalidations = 0;
        WakeUpSignIns.Of(lane, () => invalidations++).Subscribe(_ => signals.Add(invalidations));

        return (lane, signals, () => invalidations);
    }

    /// <summary>A restart publishes Connecting between the sign-out and the connect.</summary>
    [Test]
    public async Task A_connect_after_a_sign_out_signals_through_the_states_between() {
        var (lane, signals, invalidations) = Watch();

        lane.OnNext(new(ServerLaneState.Connected, Subject: "user-a"));
        lane.OnNext(new(ServerLaneState.SignedOut));
        lane.OnNext(new(ServerLaneState.Connecting));
        lane.OnNext(new(ServerLaneState.Connected, Subject: "user-a"));

        await Assert.That(signals).IsEquivalentTo([1]);
        await Assert.That(invalidations()).IsEqualTo(1);
    }

    [Test]
    public async Task A_reconnect_as_the_same_account_does_not_signal() {
        var (lane, signals, _) = Watch();

        lane.OnNext(new(ServerLaneState.Connected, Subject: "user-a"));
        lane.OnNext(new(ServerLaneState.Retrying));
        lane.OnNext(new(ServerLaneState.Connecting));
        lane.OnNext(new(ServerLaneState.Connected, Subject: "user-a"));

        await Assert.That(signals).IsEmpty();
    }

    [Test]
    public async Task A_connect_as_another_account_signals() {
        var (lane, signals, _) = Watch();

        lane.OnNext(new(ServerLaneState.Connected, Subject: "user-a"));
        lane.OnNext(new(ServerLaneState.Connecting));
        lane.OnNext(new(ServerLaneState.Connected, Subject: "user-b"));

        await Assert.That(signals).IsEquivalentTo([1]);
    }
}
