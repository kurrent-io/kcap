using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.Cli.Commands;

/// <summary>How <c>kcap setup</c> and <c>kcap login</c> report a discovery sign-in. WorkOS discovery reports its own
/// outcome from inside Core; GitHub's is read off the result here.</summary>
static class DiscoverySignin {
    /// <summary>GitHub's exchange URL is not known until the proxy answers, so its mode is the environment's guess.</summary>
    public static void Started(SetupFunnel funnel, string provider, bool forceDevice) {
        var device = provider == AuthProvider.WorkOS
            ? OAuthLoginFlow.ChooseWorkOSFlow(forceDevice) == WorkOSFlow.Device
            : forceDevice || HeadlessEnvironment.IsHeadless();

        funnel.SigninStarted(device ? SigninMode.Device : SigninMode.Browser, SigninProviders.From(provider));
    }

    /// <summary>A GitHub failure other than a denial or an unreachable proxy comes after the token was acquired, so
    /// sign-in worked; only <see cref="AuthFailureReason.NoTenantsFound"/> says the account has no workspace.</summary>
    public static void Finished(SetupFunnel funnel, string provider, AuthResult result) {
        if (provider != AuthProvider.GitHubApp) return;

        switch (result) {
            case AuthResult.Failed { Reason: AuthFailureReason.SigninDenied }:
                funnel.SigninFinished(EventResult.Error, SigninProvider.GitHub, SigninErrorKind.Denied, hasWorkspace: false);
                break;
            case AuthResult.Committed:
                funnel.SigninFinished(EventResult.Success, SigninProvider.GitHub, null, hasWorkspace: true);
                break;
            case AuthResult.Failed { Reason: AuthFailureReason.NoTenantsFound }:
                funnel.SigninFinished(EventResult.Success, SigninProvider.GitHub, null, hasWorkspace: false);
                break;
            case AuthResult.Failed { Reason: AuthFailureReason.Other }:
                funnel.SigninFinished(EventResult.Success, SigninProvider.GitHub, null, hasWorkspace: null);
                break;
            case AuthResult.Cancelled:
                funnel.SigninFinished(EventResult.Cancelled, SigninProvider.GitHub, null, hasWorkspace: false);
                break;
        }
    }
}
