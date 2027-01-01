using System.Security.Cryptography;
using System.Text;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Http;

namespace Capacitor.Cli.Core.History;

/// <summary>Whose history a store holds, and which server it is for. A token refresh keeps it; another login, profile or
/// server is another identity, which never sees this one's events.</summary>
/// <param name="Server">The server's canonical URL, which also names the tenant.</param>
/// <param name="Account">The provider and the account's id there.</param>
public sealed record HistoryIdentity(string Profile, string Server, string Account) {
    /// <summary>What the store's directory and a source's binding name the identity by; it reveals none of its parts.</summary>
    public string Key => Hash(Profile, Server, Account);

    /// <summary>Null when the profile is signed out or names no usable server: nothing says whose history it would be.</summary>
    public static HistoryIdentity? Of(string profile, string? serverUrl, StoredTokens? tokens) {
        if (tokens is null || ServerIdentity.Canonicalize(serverUrl) is not { } server) return null;

        // A token minted for another server says who the user is there, not here.
        if (tokens.ServerUrl is { } issuer && ServerIdentity.Canonicalize(issuer) != server) return null;

        // The subject outlives a renamed login.
        var account = JwtClaims.TryGetString(tokens.AccessToken, "sub") is { Length: > 0 } subject ? subject : tokens.GitHubUsername;

        return account.Length == 0 ? null : new(profile, server, $"{tokens.Provider}:{account}");
    }

    /// <summary>Who this process records to <paramref name="server"/> as now, from what this machine holds alone, so it
    /// answers offline. It has to name whoever the credentials sent to the server do.</summary>
    /// <exception cref="HistoryException">What it holds cannot be read.</exception>
    public static async Task<HistoryIdentity?> CurrentAsync(
            CapacitorServer server,
            MachineAuth machine,
            TokenStore tokens) {
        var profile = server.Profiles.Name;

        // Such a server asks for no sign-in, whatever login the profile still has for another.
        if (server.Profiles.Resolution.SendsNoBearer) return WithoutAccount(profile, server.Url);

        // A machine credential is used instead of a login, never beside one, and half of one signs nobody in.
        if (machine.Intended) return AsksForNoSignIn(server) ? WithoutAccount(profile, server.Url) : OfMachine(profile, server.Url, machine);

        try {
            if (await tokens.LoadForProfileAsync(profile).ConfigureAwait(false) is { } signedIn) return Of(profile, server.Url, signedIn);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            throw new HistoryException(HistoryBlockReason.StorageUnavailable, $"Who is signed in cannot be read: {e.Message}", e);
        }

        return AsksForNoSignIn(server) ? WithoutAccount(profile, server.Url) : null;
    }

    static bool AsksForNoSignIn(CapacitorServer server) =>
        server.Profiles.Effective?.AuthProvider is { Provider: AuthProvider.None } stamp
     && ServerIdentity.Canonicalize(stamp.ServerUrl) is { } known && known == ServerIdentity.Canonicalize(server.Url);

    // The client id outlives a new secret.
    static HistoryIdentity? OfMachine(string profile, string serverUrl, MachineAuth machine) =>
        machine.TryRead(out _) is { } credential && ServerIdentity.Canonicalize(serverUrl) is { } server
            ? new(profile, server, $"machine:{credential.ClientId}")
            : null;

    static HistoryIdentity? WithoutAccount(string profile, string serverUrl) =>
        ServerIdentity.Canonicalize(serverUrl) is { } server ? new(profile, server, AuthProvider.None) : null;

    static string Hash(params string[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))))[..32];
}
