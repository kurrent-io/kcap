using System.Text.Json;
using Capacitor.Cli.Core.Config;

namespace Capacitor.Cli.Core.Tests.Unit.Config;

public class ManagedSettingsTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    static ManagedSettings Parse(string json) {
        if (!ManagedSettings.TryParse(json, "test", out var settings)) throw new InvalidOperationException("did not parse");

        return settings;
    }

    static ProfileConfig User(Profile profile, string active = "default") =>
        new() { ActiveProfile = active, Profiles = new() { [ProfileConfig.DefaultName] = profile } };

    [Test]
    public async Task Apply_replaces_scalars_and_lists_and_merges_objects() {
        var managed = Parse("""
            {"profiles":{"default":{"server_url":"https://corp.example","excluded_repos":["corp/secret"],
              "hosts":{"npm_registry":"https://npm.corp.example/"}}}}
            """);

        var effective = managed.Apply(User(new() {
            ServerUrl     = "https://mine.example",
            ExcludedRepos = ["me/a", "me/b"],
            Hosts         = new() { Docs = "https://docs.mine.example/" },
        }));

        var profile = effective.Profiles["default"];
        await Assert.That(profile.ServerUrl).IsEqualTo("https://corp.example");
        await Assert.That(profile.ExcludedRepos).IsEquivalentTo(["corp/secret"]);
        await Assert.That(profile.Hosts!.NpmRegistry).IsEqualTo("https://npm.corp.example/");
        await Assert.That(profile.Hosts!.Docs).IsEqualTo("https://docs.mine.example/");
        await Assert.That(effective.Managed).IsSameReferenceAs(managed);
        await Assert.That(profile.ManagedKeys).IsEqualTo(ManagedProfileKeys.Of(["server_url", "excluded_repos", "hosts.npm_registry"]));
        await Assert.That(profile.ManagedKeys.Contains("hosts.docs")).IsFalse();
    }

    [Test]
    public async Task A_null_value_manages_nothing() {
        var managed = Parse("""{"profiles":{"default":{"server_url":null}}}""");

        await Assert.That(managed.Apply(User(new() { ServerUrl = "https://mine.example" })).Profiles["default"].ServerUrl)
            .IsEqualTo("https://mine.example");
        await Assert.That(managed.ManagesProfileKey("default", "server_url")).IsFalse();
        await Assert.That(managed.IsEmpty).IsTrue();
    }

    [Test]
    public async Task A_value_of_the_wrong_type_refuses_the_whole_source() {
        await Assert.That(ManagedSettings.TryParse("""{"profiles":{"default":{"update_check":"nope"}}}""", "x", out _)).IsFalse();
        await Assert.That(ManagedSettings.TryParse("[1,2]", "x", out _)).IsFalse();
        await Assert.That(ManagedSettings.TryParse("not json", "x", out _)).IsFalse();
    }

    [Test]
    public async Task Then_lays_the_later_source_over_the_earlier() {
        var merged = Parse("""{"profiles":{"default":{"server_url":"https://file.example","update_check":false}}}""")
            .Then(Parse("""{"profiles":{"default":{"server_url":"https://profile.example"}}}"""));

        var profile = merged.Apply(ProfileConfig.Fresh()).Profiles["default"];
        await Assert.That(profile.ServerUrl).IsEqualTo("https://profile.example");
        await Assert.That(profile.UpdateCheck).IsFalse();
    }

    [Test]
    public async Task Protect_puts_a_managed_path_back_and_keeps_the_rest_of_the_mutation() {
        var managed = Parse("""{"profiles":{"default":{"server_url":"https://corp.example"}}}""");
        var before  = User(new() { ServerUrl = "https://mine.example" });

        var after = managed.Protect(before, before with {
            Profiles = new() { ["default"] = new() { ServerUrl = "https://corp.example", ExcludedRepos = ["me/x"] } },
        });

        await Assert.That(after.Profiles["default"].ServerUrl).IsEqualTo("https://mine.example");
        await Assert.That(after.Profiles["default"].ExcludedRepos).IsEquivalentTo(["me/x"]);
    }

    /// The overlaid config written back whole must not create a profile the user never had.
    [Test]
    public async Task Protect_drops_a_profile_that_only_managed_settings_created() {
        var managed = Parse("""{"profiles":{"corp":{"server_url":"https://corp.example"}}}""");
        var before  = User(new() { ServerUrl = "https://mine.example" });

        var after = managed.Protect(before, managed.Apply(before));

        await Assert.That(after.Profiles.ContainsKey("corp")).IsFalse();
        await Assert.That(after.Profiles["default"].ServerUrl).IsEqualTo("https://mine.example");
    }

    [Test]
    public async Task No_managed_file_reads_exactly_what_the_user_wrote() {
        await ConfigMutator.MutateAsync(Config.Root, c => c with {
            Profiles = new(c.Profiles) { ["default"] = new() { ServerUrl = "https://mine.example", ExcludedRepos = ["me/a"] } },
        });

        var loaded = await AppConfig.LoadProfileConfig(Config.Root);
        var raw    = ConfigMutator.LoadPure(AppConfig.GetConfigPath(Config.Root));

        await Assert.That(loaded.Managed.IsEmpty).IsTrue();
        await Assert.That(JsonSerializer.Serialize(loaded, ProfileConfigJsonContext.Default.ProfileConfig))
            .IsEqualTo(JsonSerializer.Serialize(raw, ProfileConfigJsonContext.Default.ProfileConfig));
    }

    [Test]
    public async Task A_managed_file_wins_on_read_and_is_never_written_to_config_json() {
        Config.Manage("""{"profiles":{"default":{"server_url":"https://corp.example","update_check":false}}}""");

        await ConfigMutator.MutateAsync(Config.Root, c => c with {
            Profiles = new(c.Profiles) { ["default"] = new() { ServerUrl = "https://mine.example", UpdateCheck = true } },
        });
        // A writer that round-trips the effective config must not persist what it read from the managed file.
        var effective = await AppConfig.LoadProfileConfig(Config.Root);
        await ConfigMutator.MutateAsync(Config.Root, _ => effective with { MachineId = "m-1" });

        var onDisk = ConfigMutator.LoadPure(AppConfig.GetConfigPath(Config.Root));
        await Assert.That(onDisk.Profiles["default"].ServerUrl).IsEqualTo("https://mine.example");
        await Assert.That(onDisk.Profiles["default"].UpdateCheck).IsTrue();
        await Assert.That(onDisk.MachineId).IsEqualTo("m-1");

        var reread = await AppConfig.LoadProfileConfig(Config.Root);
        await Assert.That(reread.Profiles["default"].ServerUrl).IsEqualTo("https://corp.example");
        await Assert.That(reread.Profiles["default"].UpdateCheck).IsFalse();
    }

    [Test]
    public async Task An_unreadable_managed_file_is_ignored() {
        Config.Manage("{ not json");

        var loaded = await AppConfig.LoadProfileConfig(Config.Root);

        await Assert.That(loaded.Managed.IsEmpty).IsTrue();
    }

    [Test]
    public async Task A_managed_visibility_is_lower_cased_and_an_unknown_one_manages_nothing() {
        var managed = Parse("""{"profiles":{"default":{"default_visibility":"Private"},"other":{"default_visibility":"nope"}}}""");

        var effective = managed.Apply(ProfileConfig.Fresh());

        await Assert.That(effective.Profiles["default"].DefaultVisibility).IsEqualTo("private");
        await Assert.That(managed.ManagesProfileKey("other", "default_visibility")).IsFalse().Because("an unknown value must not lock in the widest default");
        await Assert.That(managed.DeclaresProfile("other")).IsFalse();
        await Assert.That(Parse("""{"profiles":{"kept":{}}}""").DeclaresProfile("kept")).IsTrue();
    }

    [Test]
    public async Task A_key_config_json_does_not_have_manages_nothing() {
        var managed = Parse("""
            {"PayloadVersion":1,"profiles":{"default":{"server_url":"https://corp.example","PayloadUUID":"x","hosts":{"docs":"https://docs.corp.example/","unknown":"https://example.test"}},
              "other":{"Unknown":true},"ghost":{"hosts":{"unknown":"https://example.test"}},"empty":{"hosts":{}}}}
            """);

        await Assert.That(managed.AllKeys).IsEquivalentTo(["profiles.default.server_url", "profiles.default.hosts.docs"]);
        await Assert.That(managed.DeclaresProfile("other")).IsFalse();
        await Assert.That(managed.DeclaresProfile("ghost")).IsFalse();
        await Assert.That(managed.DeclaresProfile("empty")).IsTrue();
    }

    [Test]
    public async Task A_managed_host_that_is_not_a_usable_url_manages_nothing() {
        var managed = Parse("""{"profiles":{"default":{"hosts":{"desktop_app_feed":"not a url","install_base":"https://mirror.example"}},"other":{"hosts":{"install_base":"ftp://x"}}}}""");

        await Assert.That(managed.ManagesProfileKey("default", "hosts.desktop_app_feed")).IsFalse();
        await Assert.That(managed.ManagesProfileKey("default", "hosts.install_base")).IsTrue();
        await Assert.That(managed.DeclaresProfile("other")).IsFalse();
        await Assert.That(managed.Apply(User(new() { Hosts = new() { DesktopAppFeed = "https://mine.example/feed" } }))
            .Profiles["default"].Hosts!.DesktopAppFeed).IsEqualTo("https://mine.example/feed");
        await Assert.That(Parse("""{"profiles":{"team":{"default_visibility":"nope","hosts":{}}}}""").DeclaresProfile("team"))
            .IsTrue().Because("an empty object management supplied is kept whatever else was dropped");
    }

    /// Writers canonicalise a server address, so the managed one can come back without its trailing slash.
    [Test]
    public async Task Protect_recognises_a_managed_server_written_back_canonicalised() {
        var managed = Parse("""{"profiles":{"default":{"server_url":"https://corp.example/"}}}""");
        var before  = User(new() { ServerUrl = "https://mine.example" });

        var after = managed.Protect(before, User(new() { ServerUrl = "https://corp.example" }));

        await Assert.That(after.Profiles["default"].ServerUrl).IsEqualTo("https://mine.example");
    }
}
