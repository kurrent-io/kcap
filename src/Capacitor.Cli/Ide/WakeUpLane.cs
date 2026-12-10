using System.Collections.Frozen;
using System.Reactive;
using System.Reactive.Linq;
using Capacitor.Client;

namespace Capacitor.Cli.Ide;

/// <summary>How the wake-up store follows the server lane's sign-in.</summary>
internal static class WakeUpLane {
    /// <summary>When the store must read again under a new credential: a connect after a sign-out, through whatever states
    /// a restart publishes between them, or a connect as another account. Only a sign-in lifts the store's halt on a server
    /// with wake-ups switched off, and it drops every value read under the old credential.</summary>
    /// <param name="invalidate">Retires the credential the reads hold, before the store reads again.</param>
    public static IObservable<Unit> SignIns(IObservable<ServerLaneStatus> lane, Action invalidate) =>
        Observable.Defer(() => {
            var account = new LaneAccount();
            var signedOut = false;

            return lane.Where(status => {
                var switched = account.SwitchedBy(status);
                if (status.State == ServerLaneState.SignedOut) signedOut = true;
                if (status.State != ServerLaneState.Connected) return false;

                var signIn = signedOut || switched;
                signedOut = false;

                return signIn;
            }).Select(_ => {
                invalidate();

                return Unit.Default;
            });
        });

    /// <summary>The store's wake-ups, withheld while the lane is signed out. The store keeps what it read until a read
    /// finds the sign-out, and a read in flight at the sign-out can still land.</summary>
    public static IObservable<IReadOnlyDictionary<string, SessionWakeUps>> WhileSignedIn(
            IObservable<IReadOnlyDictionary<string, SessionWakeUps>> wakeUps, IObservable<ServerLaneStatus> lane) =>
        wakeUps.CombineLatest(
            lane.Select(status => status.State == ServerLaneState.SignedOut).DistinctUntilChanged(),
            (current, signedOut) => signedOut ? FrozenDictionary<string, SessionWakeUps>.Empty : current);
}
