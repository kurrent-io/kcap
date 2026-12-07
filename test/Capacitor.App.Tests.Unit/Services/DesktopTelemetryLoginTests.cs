using Capacitor.App.Services;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.App.Tests.Unit.Services;

public class DesktopTelemetryLoginTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    TokenStore Tokens => AuthFixtures.NewTokenStore(Config.Root);

    Task Save(string profile) =>
        Tokens.SaveAsync(profile, new StoredTokens {
            AccessToken = "t", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), GitHubUsername = "u",
        });

    [Test]
    public async Task A_profile_holding_a_token_is_logged_in() {
        await Save("default");

        await Assert.That(await DesktopTelemetryLogin.LoggedInAsync(Tokens, "default")).IsTrue();
    }

    [Test]
    public async Task A_profile_without_a_token_or_a_name_is_not_logged_in() {
        await Save("other");

        await Assert.That(await DesktopTelemetryLogin.LoggedInAsync(Tokens, "default")).IsFalse();
        await Assert.That(await DesktopTelemetryLogin.LoggedInAsync(Tokens, null)).IsFalse();
        await Assert.That(await DesktopTelemetryLogin.LoggedInAsync(Tokens, "")).IsFalse();
    }

    [Test]
    public async Task Retargeting_reports_the_connected_servers_org_edition_and_login() {
        await Save("default");
        var sink      = new RecordingTelemetrySink();
        var telemetry = CliTelemetry.Start(
            TelemetryStartup.ForDesktopApp(null, "https://signup.example"), Config.Root, TimeProvider.System, () => sink);
        telemetry.AddSharedProperty("logged_in", false);

        await DesktopTelemetryLogin.RetargetAsync(telemetry, Tokens, "default", "https://acme.kcap.ai", TelemetryEdition.Cloud);
        telemetry.Funnel.EditionOffered();
        await telemetry.FlushAndClose();

        var e =sink.Events[^1].Properties;
        await Assert.That(e["org"]!.GetValue<string>()).IsEqualTo("acme");
        await Assert.That(e["edition"]!.GetValue<string>()).IsEqualTo("cloud");
        await Assert.That(e["logged_in"]!.GetValue<bool>()).IsTrue();
    }
}
