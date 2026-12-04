using Capacitor.Cli.Commands;
using Capacitor.Cli.Core.Config;

namespace Capacitor.Cli.Tests.Unit.Commands;

public class ManagedSettingsCommandTests {
    static ProfileConfig Effective(string managedJson, ProfileConfig? user = null) =>
        ManagedSettings.TryParse(managedJson, "test", out var managed)
            ? managed.Apply(user ?? ProfileConfig.Fresh())
            : throw new InvalidOperationException("did not parse");

    [Test]
    public async Task A_managed_key_is_refused_and_an_unmanaged_one_is_not() {
        var effective = Effective("""{"profiles":{"default":{"excluded_paths":["/corp"],"hosts":{"npm_registry":"https://npm.corp.example/"}}}}""");

        await Assert.That(ConfigCommand.ManagedRefusal(effective, "default", "excluded_paths")).IsNotNull();
        await Assert.That(ConfigCommand.ManagedRefusal(effective, "default", "hosts.npm_registry")).IsNotNull();
        await Assert.That(ConfigCommand.ManagedRefusal(effective, "default", "hosts.docs")).IsNull();
        await Assert.That(ConfigCommand.ManagedRefusal(effective, "other", "excluded_paths")).IsNull();
    }

    [Test]
    public async Task Setup_takes_the_managed_server_of_the_managed_active_profile() {
        var user = new ProfileConfig {
            ActiveProfile = "mine",
            Profiles      = new() { ["mine"] = new() { ServerUrl = "https://mine.example" } },
        };

        var effective = Effective("""{"active_profile":"corp","profiles":{"corp":{"server_url":"https://corp.example/"}}}""", user);

        await Assert.That(SetupCommand.ManagedServerUrl(effective)).IsEqualTo("https://corp.example");
        await Assert.That(SetupCommand.ManagedServerUrl(Effective("{}", user))).IsNull();
    }

    [Test]
    [Arguments(false, false, true)]
    [Arguments(true, false, true)]
    [Arguments(true, true, false)]
    public async Task Setup_says_when_import_past_sessions_answers_for_it(bool policy, bool skipped, bool says) =>
        await Assert.That(SetupCommand.ImportPolicyLine(policy, skipped) is not null).IsEqualTo(says);

    [Test]
    public async Task Setup_asks_about_imports_when_nothing_is_set() =>
        await Assert.That(SetupCommand.ImportPolicyLine(null, false)).IsNull();

    [Test]
    public async Task Only_an_explicit_false_turns_the_git_hook_off() {
        await Assert.That(GitHookInstaller.Wanted(null)).IsTrue();
        await Assert.That(GitHookInstaller.Wanted(new Profile())).IsTrue();
        await Assert.That(GitHookInstaller.Wanted(new Profile { GitHook = true })).IsTrue();
        await Assert.That(GitHookInstaller.Wanted(new Profile { GitHook = false })).IsFalse();
    }

    [Test]
    [Arguments("git_hook", "false")]
    [Arguments("import_past_sessions", "true")]
    [Arguments("hosts.install_base", "https://mirror.example")]
    [Arguments("hosts.install_releases", "https://mirror.example/releases")]
    [Arguments("hosts.desktop_app_feed", "https://mirror.example/desktop/osx-arm64/")]
    public async Task The_new_keys_round_trip_through_set_and_unset(string key, string value) {
        var set   = ConfigCommand.ApplySet(new Profile(), key, value);
        var unset = ConfigCommand.ApplyUnset(set, key);

        await Assert.That(new object?[] { set.GitHook, set.ImportPastSessions, set.Hosts?.InstallBase, set.Hosts?.InstallReleases, set.Hosts?.DesktopAppFeed }
            .Count(v => v is not null)).IsEqualTo(1);
        await Assert.That(unset.GitHook).IsNull();
        await Assert.That(unset.ImportPastSessions).IsNull();
        await Assert.That(unset.Hosts?.InstallBase).IsNull();
        await Assert.That(unset.Hosts?.InstallReleases).IsNull();
        await Assert.That(unset.Hosts?.DesktopAppFeed).IsNull();
    }
}
