using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Tests.Unit.Telemetry;

public class ServerSigninOutcomeTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    /// <summary>Every login result ends a known server's sign-in once, under the provider it started with.</summary>
    [Test]
    [Arguments("committed", "success/github//true")]
    [Arguments("unsaved", "error/github/failed/")]
    [Arguments("denied", "error/github/denied/")]
    [Arguments("unreachable", "error/github/failed/")]
    [Arguments("cancelled", "cancelled/github//")]
    public async Task A_login_result_ends_the_sign_in_once(string outcome, string expected) {
        var probe = TelemetryProbe.Live("login", Config.Root);
        probe.Funnel.SigninStarted(SigninMode.Browser, SigninProvider.GitHub);
        AuthResult result = outcome switch {
            "committed"   => new AuthResult.Committed("acme", "https://acme.kcap.ai", AuthProvider.GitHubApp, "ana", []),
            "unsaved"     => new AuthResult.Committed("acme", "https://acme.kcap.ai", AuthProvider.GitHubApp, "ana", [], CredentialSaved: false),
            "denied"      => new AuthResult.Failed("denied", AuthFailureReason.SigninDenied),
            "unreachable" => new AuthResult.Failed("unreachable", AuthFailureReason.Unreachable),
            _             => new AuthResult.Cancelled(),
        };

        ServerSigninOutcome.Settle(probe.Funnel, result);
        ServerSigninOutcome.Settle(probe.Funnel, result);

        await Assert.That(string.Join(",", probe.Captured("setup_signin_finished")
            .Select(e => $"{e.Properties["result"]}/{e.Properties["provider"]}/{e.Properties["error_kind"]}/{e.Properties["has_workspace"]}"))).IsEqualTo(expected);
    }
}
