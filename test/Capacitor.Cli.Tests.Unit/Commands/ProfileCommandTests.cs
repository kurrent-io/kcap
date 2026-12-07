using System.Text.Json;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;

namespace Capacitor.Cli.Tests.Unit.Commands;

public class ProfileCommandTests {
    [TempConfigRoot] public required TempConfigRoot Config { get; init; }

    [Test]
    public async Task AddProfile_CreatesNewProfile() {
        var configPath = AppConfig.GetConfigPath(Config.Root);

        var initial = new ProfileConfig {
            Profiles = new() {
                ["default"] = new() { ServerUrl = "https://default.com" }
            }
        };
        await File.WriteAllTextAsync(configPath,
            JsonSerializer.Serialize(initial, ProfileConfigJsonContextIndented.Default.ProfileConfig));

        var result = await new ProfileCommand(Config.Root, new FixedCapacitorHttpClient(), AuthFixtures.NewTokenStore(Config.Root)).AddProfile(
            "contoso", "https://contoso.kcap.io",
            ["github.com/contoso/*"]
        );

        await Assert.That(result).IsEqualTo(0);

        var json = await File.ReadAllTextAsync(configPath);
        var config = JsonSerializer.Deserialize(json, ProfileConfigJsonContext.Default.ProfileConfig)!;

        await Assert.That(config.Profiles).ContainsKey("contoso");
        await Assert.That(config.Profiles["contoso"].ServerUrl).IsEqualTo("https://contoso.kcap.io");
        await Assert.That(config.Profiles["contoso"].Remotes).Contains("github.com/contoso/*");
    }

    [Test]
    public async Task RemoveProfile_DeletesProfile() {
        var configPath = AppConfig.GetConfigPath(Config.Root);

        var initial = new ProfileConfig {
            Profiles = new() {
                ["default"] = new() { ServerUrl = "https://default.com" },
                ["contoso"] = new() { ServerUrl = "https://contoso.com" }
            }
        };
        await File.WriteAllTextAsync(configPath,
            JsonSerializer.Serialize(initial, ProfileConfigJsonContextIndented.Default.ProfileConfig));

        var result = await new ProfileCommand(Config.Root, new FixedCapacitorHttpClient(), AuthFixtures.NewTokenStore(Config.Root)).RemoveProfile("contoso");

        await Assert.That(result).IsEqualTo(0);

        var json = await File.ReadAllTextAsync(configPath);
        var config = JsonSerializer.Deserialize(json, ProfileConfigJsonContext.Default.ProfileConfig)!;

        await Assert.That(config.Profiles).DoesNotContainKey("contoso");
    }

    /// A profile name becomes a file name, and experimental.json keeps app-wide switches under "/app".
    [Test]
    [Arguments("/app")]
    [Arguments("a/b")]
    [Arguments("..")]
    [Arguments(" ")]
    public async Task AddProfile_refuses_a_name_that_cannot_be_a_file_name(string name) {
        var configPath = AppConfig.GetConfigPath(Config.Root);

        var result = await new ProfileCommand(Config.Root, new FixedCapacitorHttpClient(), AuthFixtures.NewTokenStore(Config.Root)).AddProfile(
            name, "https://contoso.kcap.io", remotes: []);

        await Assert.That(result).IsEqualTo(1);
        await Assert.That(File.Exists(configPath) && (await File.ReadAllTextAsync(configPath)).Contains($"\"{name}\"")).IsFalse();
    }

    [Test]
    public async Task AddProfile_SchemeLessInput_AddsHttpsAndStoresNormalizedUrl() {
        var configPath = AppConfig.GetConfigPath(Config.Root);

        var initial = new ProfileConfig {
            Profiles = new() {
                ["default"] = new() { ServerUrl = "https://default.com" }
            }
        };
        await File.WriteAllTextAsync(configPath,
            JsonSerializer.Serialize(initial, ProfileConfigJsonContextIndented.Default.ProfileConfig));

        // skipProbe defaults to true → no network, falls back to loopback heuristic.
        var result = await new ProfileCommand(Config.Root, new FixedCapacitorHttpClient(), AuthFixtures.NewTokenStore(Config.Root)).AddProfile(
            "contoso", "contoso.kcap.io", remotes: []);

        await Assert.That(result).IsEqualTo(0);

        var saved = JsonSerializer.Deserialize(
            await File.ReadAllTextAsync(configPath),
            ProfileConfigJsonContextIndented.Default.ProfileConfig)!;

        await Assert.That(saved.Profiles["contoso"].ServerUrl).IsEqualTo("https://contoso.kcap.io");
    }

    [Test]
    public async Task RemoveProfile_CannotRemoveDefault() {
        var configPath = AppConfig.GetConfigPath(Config.Root);

        var initial = new ProfileConfig {
            Profiles = new() {
                ["default"] = new() { ServerUrl = "https://default.com" }
            }
        };
        await File.WriteAllTextAsync(configPath,
            JsonSerializer.Serialize(initial, ProfileConfigJsonContextIndented.Default.ProfileConfig));

        var result = await new ProfileCommand(Config.Root, new FixedCapacitorHttpClient(), AuthFixtures.NewTokenStore(Config.Root)).RemoveProfile("default");

        await Assert.That(result).IsEqualTo(1);

        var json = await File.ReadAllTextAsync(configPath);
        var config = JsonSerializer.Deserialize(json, ProfileConfigJsonContext.Default.ProfileConfig)!;
        await Assert.That(config.Profiles).ContainsKey("default");
    }

    [Test]
    public async Task RemoveProfile_DeletesTheToken() {
        var configPath = AppConfig.GetConfigPath(Config.Root);
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new ProfileConfig {
            Profiles = new() { ["default"] = new() { ServerUrl = "https://default.com" }, ["contoso"] = new() { ServerUrl = "https://contoso.com" } }
        }, ProfileConfigJsonContextIndented.Default.ProfileConfig));
        var tokens = AuthFixtures.NewTokenStore(Config.Root);
        await tokens.SaveAsync("contoso", new StoredTokens { AccessToken = "at", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), GitHubUsername = "test", Provider = AuthProvider.GitHubApp });

        var result = await new ProfileCommand(Config.Root, new FixedCapacitorHttpClient(), tokens).RemoveProfile("contoso");

        await Assert.That(result).IsEqualTo(0);
        await Assert.That(File.Exists(Config.PathTo("tokens", "contoso.json"))).IsFalse();
    }

    [Test]
    public async Task RemoveProfile_RefusesTheActiveProfile() {
        var configPath = AppConfig.GetConfigPath(Config.Root);
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new ProfileConfig {
            ActiveProfile = "contoso",
            Profiles = new() { ["default"] = new() { ServerUrl = "https://default.com" }, ["contoso"] = new() { ServerUrl = "https://contoso.com" } }
        }, ProfileConfigJsonContextIndented.Default.ProfileConfig));

        var result = await new ProfileCommand(Config.Root, new FixedCapacitorHttpClient(), AuthFixtures.NewTokenStore(Config.Root)).RemoveProfile("contoso");

        await Assert.That(result).IsEqualTo(1);
        var config = JsonSerializer.Deserialize(await File.ReadAllTextAsync(configPath), ProfileConfigJsonContext.Default.ProfileConfig)!;
        await Assert.That(config.Profiles).ContainsKey("contoso");
        await Assert.That(config.ActiveProfile).IsEqualTo("contoso");
    }

    [Test]
    public async Task RemoveProfile_UnknownProfileFails() {
        var result = await new ProfileCommand(Config.Root, new FixedCapacitorHttpClient(), AuthFixtures.NewTokenStore(Config.Root)).RemoveProfile("nope");

        await Assert.That(result).IsEqualTo(1);
    }
}
