using System.Reactive;
using System.Reactive.Linq;
using Capacitor.Client;

namespace Capacitor.Cli.Ide;

/// <summary>When the wake-up store must read again under a new credential: a connect after a sign-out, through whatever
/// states a restart publishes between them, or a connect as another account. Only a sign-in lifts the store's halt on a
/// server with wake-ups switched off.</summary>
internal static class WakeUpSignIns {
    /// <param name="invalidate">Retires the credential the reads hold, before the store reads again.</param>
    public static IObservable<Unit> Of(IObservable<ServerLaneStatus> lane, Action invalidate) =>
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
}
