using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Telemetry;

/// <summary>Ends a sign-in to a known server once its login result is known. The server is the workspace, so a
/// success always has one.</summary>
public static class ServerSigninOutcome {
    public static void Settle(SetupFunnel funnel, AuthResult result) {
        if (funnel.OpenSigninProvider is not { } provider) return;

        switch (result) {
            case AuthResult.Committed { CredentialSaved: true }:
                funnel.SigninFinished(EventResult.Success, provider, null, hasWorkspace: true);
                break;
            case AuthResult.Cancelled:
                funnel.SigninFinished(EventResult.Cancelled, provider, null, hasWorkspace: null);
                break;
            case AuthResult.Failed { Reason: AuthFailureReason.SigninDenied }:
                funnel.SigninFinished(EventResult.Error, provider, SigninErrorKind.Denied, hasWorkspace: null);
                break;
            default:
                funnel.SigninFinished(EventResult.Error, provider, SigninErrorKind.Failed, hasWorkspace: null);
                break;
        }
    }
}
