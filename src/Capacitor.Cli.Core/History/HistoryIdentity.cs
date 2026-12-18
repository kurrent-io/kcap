using System.Security.Cryptography;
using System.Text;
using Capacitor.Cli.Core.Auth;

namespace Capacitor.Cli.Core.History;

/// <summary>Whose history a store holds, and which server it is for. A token refresh keeps it; another login, profile or
/// server is another identity, which never sees this one's events.</summary>
/// <param name="Server">The server's canonical URL, which also names the tenant.</param>
/// <param name="Account">The provider and the account's id there.</param>
public sealed record HistoryIdentity(string Profile, string Server, string Account) {
    /// <summary>What the store's directory and a source's binding name the identity by; it reveals none of its parts.</summary>
    public string Key { get; } = Hash(Profile, Server, Account);

    /// <summary>Null when the profile is signed out or names no usable server: nothing says whose history it would be.</summary>
    public static HistoryIdentity? Of(string profile, string? serverUrl, StoredTokens? tokens) {
        if (tokens is null || ServerIdentity.Canonicalize(serverUrl) is not { } server) return null;

        // A token minted for another server says who the user is there, not here.
        if (tokens.ServerUrl is { } issuer && ServerIdentity.Canonicalize(issuer) != server) return null;

        // The subject outlives a renamed login.
        var account = JwtClaims.TryGetString(tokens.AccessToken, "sub") is { Length: > 0 } subject ? subject : tokens.GitHubUsername;

        return account.Length == 0 ? null : new(profile, server, $"{tokens.Provider}:{account}");
    }

    static string Hash(params string[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))))[..32];
}
