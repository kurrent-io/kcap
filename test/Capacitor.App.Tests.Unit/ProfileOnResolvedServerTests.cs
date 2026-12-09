using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using AppUnderTest = Capacitor.App.App;

namespace Capacitor.App.Tests.Unit;

/// Which profile Settings and the rail label stand for: under a URL override, the active profile only when it names
/// the overriding server.
public class ProfileOnResolvedServerTests {
    static ProfileContext Context(string? selected, string resolvedUrl) {
        var config = new ProfileConfig {
            ActiveProfile = "work",
            Profiles = new Dictionary<string, Profile> { ["work"] = new() { ServerUrl = "https://work.example" } },
        };
        var profile = selected is null ? null : config.Profiles[selected];
        var source = selected is null ? UrlSource.Environment : UrlSource.Profile;
        return new ProfileContext(new ResolvedProfile(resolvedUrl, selected, profile, null, source), config);
    }

    [Test]
    public async Task A_selected_profile_is_used_as_is() =>
        await Assert.That(AppUnderTest.ProfileOnResolvedServer(Context("work", "https://work.example"))).IsEqualTo("work");

    [Test]
    public async Task An_override_naming_the_active_profiles_server_falls_back_to_that_profile() =>
        await Assert.That(AppUnderTest.ProfileOnResolvedServer(Context(null, "https://WORK.example/"))).IsEqualTo("work");

    [Test]
    public async Task An_override_naming_another_server_has_no_profile() =>
        await Assert.That(AppUnderTest.ProfileOnResolvedServer(Context(null, "https://other.example"))).IsNull();

    [Test]
    public async Task No_context_has_no_profile() =>
        await Assert.That(AppUnderTest.ProfileOnResolvedServer(null)).IsNull();
}
