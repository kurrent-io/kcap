using System.Collections.Frozen;
using System.Reactive.Subjects;
using Capacitor.Cli.Ide;
using Capacitor.Client;

namespace Capacitor.Cli.Tests.Unit.Ide;

public class WakeUpLaneTests {
    static (Subject<ServerLaneStatus> Lane, List<int> Signals, Func<int> Invalidations) Watch() {
        var lane = new Subject<ServerLaneStatus>();
        var signals = new List<int>();
        var invalidations = 0;
        WakeUpLane.SignIns(lane, () => invalidations++).Subscribe(_ => signals.Add(invalidations));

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

    /// <summary>What the store read before the sign-out stays in it until a read finds the sign-out.</summary>
    [Test]
    public async Task Wake_ups_are_withheld_while_signed_out() {
        var lane = new BehaviorSubject<ServerLaneStatus>(new(ServerLaneState.Connected, Subject: "user-a"));
        var store = new BehaviorSubject<IReadOnlyDictionary<string, SessionWakeUps>>(FrozenDictionary<string, SessionWakeUps>.Empty);
        IReadOnlyDictionary<string, SessionWakeUps>? shown = null;
        using var _ = WakeUpLane.WhileSignedIn(store, lane).Subscribe(value => shown = value);
        var fireAt = new DateTimeOffset(2026, 1, 2, 4, 0, 0, TimeSpan.Zero);
        var read = new Dictionary<string, SessionWakeUps> {
            ["s1"] = new([new PendingWakeUp(Guid.NewGuid(), fireAt, "Check CI", Claimed: false)], fireAt.AddHours(-1)),
        };

        store.OnNext(read);
        var signedIn = shown;
        lane.OnNext(new(ServerLaneState.SignedOut));
        var signedOut = shown;
        lane.OnNext(new(ServerLaneState.Connected, Subject: "user-a"));

        await Assert.That(signedIn!.Count).IsEqualTo(1);
        await Assert.That(signedOut!.Count).IsEqualTo(0);
        await Assert.That(shown!.Count).IsEqualTo(1);
    }
}
