using Capacitor.App.Services;
using Capacitor.Cli.Core.Config;

namespace Capacitor.App.Tests.Unit.Services;

public class SettingsProfileStoreManagedTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    /// The store is bound to the effective server, which differs from the user's own server_url once management sets
    /// one; an unmanaged edit must still save, onto the user's entry, without persisting the managed server.
    [Test]
    public async Task A_managed_server_still_lets_unmanaged_settings_save() {
        ConfigMutator.Mutate(Config.Root, _ => new ProfileConfig {
            Profiles = new() { ["default"] = new Profile { ServerUrl = "https://mine.example" } },
        });
        Config.Manage("""{"profiles":{"default":{"server_url":"https://corp.example"}}}""");
        var store = new SettingsProfileStore(Config.Root, "default", "https://corp.example");

        await store.SaveCapacityAsync(3, CancellationToken.None);

        var onDisk = ConfigMutator.LoadPure(AppConfig.GetConfigPath(Config.Root)).Profiles["default"];
        await Assert.That(onDisk.Daemon!.MaxAgents).IsEqualTo(3);
        await Assert.That(onDisk.ServerUrl).IsEqualTo("https://mine.example");
    }

    [Test]
    public async Task A_server_change_still_blocks_edits() {
        ConfigMutator.Mutate(Config.Root, _ => new ProfileConfig {
            Profiles = new() { ["default"] = new Profile { ServerUrl = "https://mine.example" } },
        });
        var store = new SettingsProfileStore(Config.Root, "default", "https://other.example");

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveCapacityAsync(3, CancellationToken.None));
    }
}
