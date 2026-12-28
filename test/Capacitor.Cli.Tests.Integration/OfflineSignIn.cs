using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Sqlite;
using Capacitor.Cli.Sqlite.History;

namespace Capacitor.Cli.Tests.Integration;

static class OfflineSignIn {
    /// <summary>Signs the machine in without a server, and opens the store that identity records into.</summary>
    public static async Task<SqliteSessionHistory> OpenHistoryAsync(TempConfigRoot config, string url) {
        var tokens = new StoredTokens {
            AccessToken = AccessTokens.ForSubject("user-1"), ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), GitHubUsername = "someone", ServerUrl = ServerIdentity.Canonicalize(url),
        };
        await AuthFixtures.NewTokenStore(config.Root).SaveAsync("default", tokens);

        return new SqliteSessionHistory(new HistoryLocation(config.Root).Database(HistoryIdentity.Of("default", url, tokens)!), () => {
            SqliteNativeResolver.Register();

            return true;
        }, TimeProvider.System);
    }
}
