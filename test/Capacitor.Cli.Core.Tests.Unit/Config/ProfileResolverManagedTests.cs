using Capacitor.Cli.Core.Config;

namespace Capacitor.Cli.Core.Tests.Unit.Config;

public class ProfileResolverManagedTests {
    static ProfileConfig Config(string managedJson) {
        var user = new ProfileConfig {
            ActiveProfile = "default",
            Profiles = new() {
                ["default"] = new() { ServerUrl = "https://mine.example" },
                ["other"]   = new() { ServerUrl = "https://other.example" },
            },
            ProfileBindings = new() { ["/repos/bound"] = "other" },
        };

        return ManagedSettings.TryParse(managedJson, "test", out var managed)
            ? managed.Apply(user)
            : throw new InvalidOperationException("did not parse");
    }

    static ResolvedProfile Resolve(
            ProfileConfig config, string? cli = null, string? envUrl = null, string? envProfile = null,
            RepoConfig? repo = null, string? repoPath = null) =>
        new ProfileResolver(config, cli, envUrl, envProfile, repo, [], repoPath).Resolve();

    [Test]
    public async Task A_managed_server_url_outranks_the_flag_and_the_environment() {
        var config = Config("""{"profiles":{"default":{"server_url":"https://corp.example"}}}""");

        var flag = Resolve(config, cli: "https://flag.example");
        var env  = Resolve(config, envUrl: "https://env.example");

        await Assert.That(flag.ServerUrl).IsEqualTo("https://corp.example");
        await Assert.That(flag.Source).IsEqualTo(UrlSource.Managed);
        await Assert.That(env.ServerUrl).IsEqualTo("https://corp.example");
        await Assert.That(env.ProfileName).IsEqualTo("default");
    }

    [Test]
    public async Task A_managed_active_profile_outranks_every_way_of_choosing_one() {
        var config = Config("""{"active_profile":"default","profiles":{"default":{"server_url":"https://corp.example"}}}""");

        var named = Resolve(config, envProfile: "other");
        var bound = Resolve(config, repoPath: "/repos/bound");
        var repo  = Resolve(config, repo: new RepoConfig { Profile = "other" });

        foreach (var resolved in new[] { named, bound, repo }) {
            await Assert.That(resolved.ProfileName).IsEqualTo("default");
            await Assert.That(resolved.ServerUrl).IsEqualTo("https://corp.example");
        }
    }

    [Test]
    public async Task A_profile_the_managed_settings_leave_alone_keeps_todays_precedence() {
        var config = Config("""{"profiles":{"default":{"server_url":"https://corp.example"}}}""");

        var named = Resolve(config, envProfile: "other");

        await Assert.That(named.ProfileName).IsEqualTo("other");
        await Assert.That(named.ServerUrl).IsEqualTo("https://other.example");
        await Assert.That(named.Source).IsEqualTo(UrlSource.Profile);
    }

    [Test]
    public async Task Without_managed_settings_the_flag_still_wins() {
        var config = Config("{}");

        var flag = Resolve(config, cli: "https://flag.example");

        await Assert.That(flag.ServerUrl).IsEqualTo("https://flag.example");
        await Assert.That(flag.Source).IsEqualTo(UrlSource.CommandLine);
    }
}
