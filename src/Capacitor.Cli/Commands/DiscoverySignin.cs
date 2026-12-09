using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.Cli.Commands;

/// <summary>How <c>kcap setup</c> and <c>kcap login</c> report a discovery sign-in.</summary>
static class DiscoverySignin {
    /// <summary>GitHub's exchange URL is not known until the proxy answers, so its mode is the environment's guess.</summary>
    public static void Started(SetupFunnel funnel, string provider, bool forceDevice) {
        var device = provider == AuthProvider.WorkOS
            ? OAuthLoginFlow.ChooseWorkOSFlow(forceDevice) == WorkOSFlow.Device
            : forceDevice || HeadlessEnvironment.IsHeadless();

        funnel.SigninStarted(device ? SigninMode.Device : SigninMode.Browser, SigninProviders.From(provider));
    }

    public static void Finished(SetupFunnel funnel, string provider, AuthResult result) =>
        DiscoverySigninOutcome.Settle(funnel, SigninProviders.From(provider), result);
}
