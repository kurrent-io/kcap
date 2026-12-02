using System.Text.Json;
using Capacitor.App.Services;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.App.Tests.Unit.Services;

public class DesktopTelemetryProfileTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    void Save(Profile profile) =>
        File.WriteAllText(
            AppConfig.GetConfigPath(Config.Root),
            JsonSerializer.Serialize(
                new ProfileConfig { ActiveProfile = "default", Profiles = new() { ["default"] = profile } },
                ProfileConfigJsonContext.Default.ProfileConfig));

    DesktopTelemetryProfile Resolve() => DesktopTelemetryProfile.Resolve(Config.Root, ProfileOverrides.None, NoLocalInstallation.Root);

    [Test]
    public async Task The_profiles_telemetry_host_and_server_decide_where_and_what_the_app_reports() {
        Save(new Profile { ServerUrl = "https://acme.kcap.ai", Hosts = new HostsSettings { Telemetry = "https://ph.example/" } });

        var profile = Resolve();

        await Assert.That(profile.Endpoint).IsEqualTo("https://ph.example");
        await Assert.That(profile.ServerUrl).IsEqualTo("https://acme.kcap.ai");
        await Assert.That(profile.Edition).IsEqualTo(TelemetryEdition.Cloud);
    }

    [Test]
    public async Task A_profile_without_a_telemetry_host_reports_to_the_default() {
        Save(new Profile { ServerUrl = "https://kcap.example" });

        var profile = Resolve();

        await Assert.That(profile.Endpoint).IsEqualTo(HostsSettings.DefaultTelemetry);
        await Assert.That(profile.Edition).IsEqualTo(TelemetryEdition.SelfHosted);
    }

    [Test]
    public async Task No_saved_config_reports_to_the_default_with_no_edition() {
        var profile = Resolve();

        await Assert.That(profile.Endpoint).IsEqualTo(HostsSettings.DefaultTelemetry);
        await Assert.That(profile.Edition).IsEqualTo(TelemetryEdition.None);
    }

    [Test]
    public async Task The_app_starts_its_telemetry_on_the_profiles_host_edition_and_server() {
        var profile = new DesktopTelemetryProfile("https://acme.kcap.ai", "default", "https://ph.example", TelemetryEdition.Cloud);

        var startup = App.DesktopTelemetry(null, "https://signup.example", UnsavedConsent.Pending, profile);

        await Assert.That(startup.Endpoint).IsEqualTo("https://ph.example");
        await Assert.That(startup.Edition).IsEqualTo(TelemetryEdition.Cloud);
        await Assert.That(startup.ServerUrl).IsEqualTo("https://acme.kcap.ai");
        await Assert.That(startup.Unsaved).IsEqualTo(UnsavedConsent.Pending);
        await Assert.That(startup.Suppressed).IsFalse();
    }

    [Test]
    public async Task Without_a_profile_the_app_starts_its_telemetry_on_the_defaults() {
        var startup = App.DesktopTelemetry(new UninstallMode(false), "https://signup.example");

        await Assert.That(startup.Endpoint).IsEqualTo(HostsSettings.DefaultTelemetry);
        await Assert.That(startup.Edition).IsEqualTo(TelemetryEdition.None);
        await Assert.That(startup.ServerUrl).IsNull();
        await Assert.That(startup.Suppressed).IsTrue();
    }
}
