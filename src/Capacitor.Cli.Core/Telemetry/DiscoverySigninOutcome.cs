using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Telemetry;

/// <summary>Ends a discovery sign-in that is still open once its result is known, so every start has one finish.
/// WorkOS discovery reports the outcomes it can see itself; this covers the exits before and around it.</summary>
public static class DiscoverySigninOutcome {
    public static void Settle(SetupFunnel funnel, SigninProvider provider, AuthResult result) {
        if (!funnel.SigninPending) return;

        switch (result) {
            case AuthResult.Committed:
                funnel.SigninFinished(EventResult.Success, provider, null, hasWorkspace: true);
                break;
            case AuthResult.Cancelled:
                funnel.SigninFinished(EventResult.Cancelled, provider, null, hasWorkspace: false);
                break;
            case AuthResult.Failed { Reason: AuthFailureReason.SigninDenied }:
                funnel.SigninFinished(EventResult.Error, provider, SigninErrorKind.Denied, hasWorkspace: false);
                break;
            case AuthResult.Failed { Reason: AuthFailureReason.NoTenantsFound }:
                funnel.SigninFinished(EventResult.Success, provider, null, hasWorkspace: false);
                break;
            // GitHub fails this way only after its token was acquired: sign-in worked, listing workspaces did not.
            case AuthResult.Failed { Reason: AuthFailureReason.Other } when provider == SigninProvider.GitHub:
                funnel.SigninFinished(EventResult.Success, provider, null, hasWorkspace: null);
                break;
            default:
                funnel.SigninFinished(EventResult.Error, provider, SigninErrorKind.Failed, hasWorkspace: false);
                break;
        }
    }
}
