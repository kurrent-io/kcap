using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Http;
using Microsoft.Extensions.DependencyInjection;
using WireMock.Server;

namespace Capacitor.Tests.Helpers;

/// Builds the real authenticated HTTP lane against a WireMock server.
public static class WireMockLane {
    public static async Task<(ICapacitorHttpClient Http, ProfileContext Profiles, ServiceProvider Provider)> BuildAsync(WireMockServer server, ConfigRoot root) {
        var profiles = Resolutions.At(server.Url!, root);
        await AuthFixtures.NewTokenStore(root).SaveAsync(profiles.Name, new StoredTokens {
            AccessToken = "tok", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), GitHubUsername = "alice",
            Provider = AuthProvider.GitHubApp, ServerUrl = server.Url!,
        });
        var provider = new ServiceCollection()
            .AddSingleton(root).AddSingleton(profiles).AddSingleton(new CapacitorServer(server.Url!, root, profiles))
            .AddCapacitorHttp(ProfileOverrides.None, MachineAuth.None).BuildValidated();
        return (provider.GetRequiredService<ICapacitorHttpClient>(), profiles, provider);
    }
}
