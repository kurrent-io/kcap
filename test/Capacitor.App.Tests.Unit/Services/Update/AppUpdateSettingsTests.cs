using Capacitor.App.Services.Update;
using Capacitor.Cli.Core.Config;

namespace Capacitor.App.Tests.Unit.Services.Update;

public class AppUpdateSettingsTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    AppUpdateSettings Settings => new(Config.Root, _ => null);

    [Test]
    public async Task The_users_choices_are_saved_to_the_active_profile() {
        await Assert.That(await Settings.SetCheckAsync(false)).IsNull();
        await Assert.That(await Settings.SetFeedAsync("https://mirror.example/feed/")).IsNull();

        var state = Settings.Read();
        await Assert.That(state.CheckEnabled).IsFalse();
        await Assert.That(state.Feed).IsEqualTo("https://mirror.example/feed/");
        await Assert.That(state.EffectiveFeed).IsEqualTo("https://mirror.example/feed/");

        var onDisk = ConfigMutator.LoadPure(AppConfig.GetConfigPath(Config.Root)).Profiles["default"];
        await Assert.That(onDisk.UpdateCheck).IsFalse();
        await Assert.That(onDisk.Hosts!.DesktopAppFeed).IsEqualTo("https://mirror.example/feed/");
    }

    [Test]
    public async Task An_invalid_feed_is_refused_and_an_empty_one_clears_it() {
        await Assert.That(await Settings.SetFeedAsync("not a url")).IsNotNull();

        await Settings.SetFeedAsync("https://mirror.example/feed/");
        await Assert.That(await Settings.SetFeedAsync("  ")).IsNull();
        await Assert.That(Settings.Read().Feed).IsNull();
    }

    [Test]
    public async Task Managed_settings_are_reported_and_cannot_be_changed() {
        Config.Manage("""{"profiles":{"default":{"update_check":false,"hosts":{"desktop_app_feed":"https://corp.example/feed/"}}}}""");

        var state = Settings.Read();
        await Assert.That(state.CheckManaged).IsTrue();
        await Assert.That(state.FeedManaged).IsTrue();
        await Assert.That(state.CheckEnabled).IsFalse();
        await Assert.That(state.EffectiveFeed).IsEqualTo("https://corp.example/feed/");
        await Assert.That(state.ManagedKeys).Contains("profiles.default.update_check");

        await Assert.That(await Settings.SetCheckAsync(true)).IsNotNull();
        await Assert.That(await Settings.SetFeedAsync("https://mine.example/feed/")).IsNotNull();
        await Assert.That(File.Exists(AppConfig.GetConfigPath(Config.Root))).IsFalse();
    }
}
