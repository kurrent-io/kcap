using System.Text.Json;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Http;

namespace Capacitor.Cli.Core.Telemetry;

/// <summary>Resolves the signed-in server relay target from local disk only (never refreshes or hits the network).</summary>
public static class TelemetryRelay {
    public const string EventsPath            = "/api/analytics/events";
    public const string LinkAnonymousIdHeader = "X-Kcap-Link-Anonymous-Id";

    public static TelemetryRelayTarget? Resolve(
            ConfigRoot config, string? profileName, string? serverUrl, string source, TimeProvider time) {
        try {
            if (string.IsNullOrWhiteSpace(serverUrl) || !Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri)
             || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))) return null;

            var profile = string.IsNullOrWhiteSpace(profileName) ? "default" : profileName;
            if (!TokenStore.IsValidProfileName(profile)) return null;

            var tokens = ReadLocalTokens(config, profile);
            if (tokens is null || string.IsNullOrEmpty(tokens.AccessToken)) return null;
            if (tokens.IsExpiredAt(time.GetUtcNow())) return null;
            // Fail closed: never send a legacy/unbound bearer token to a server it was not issued for.
            if (string.IsNullOrWhiteSpace(tokens.ServerUrl) || !ServerIdentity.Matches(tokens.ServerUrl, serverUrl))
                return null;

            var agent = source == TelemetryStartup.DesktopSource ? ClientAgent.Desktop : ClientAgent.Cli;
            return new TelemetryRelayTarget(serverUrl.TrimEnd('/'), tokens.AccessToken, agent.UserAgent);
        } catch {
            return null;
        }
    }

    static StoredTokens? ReadLocalTokens(ConfigRoot config, string profile) {
        var profilePath = Path.Combine(config.Path("tokens"), $"{profile}.json");
        if (TryDeserialize(profilePath) is { } tokens) return tokens;

        if (string.Equals(profile, "default", StringComparison.Ordinal) && !File.Exists(profilePath))
            return TryDeserialize(config.Path("tokens.json"));

        return null;
    }

    static StoredTokens? TryDeserialize(string path) {
        try {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize(File.ReadAllText(path), CapacitorJsonContext.Default.StoredTokens);
        } catch {
            return null;
        }
    }
}
