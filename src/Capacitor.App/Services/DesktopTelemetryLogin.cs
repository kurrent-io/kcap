using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Telemetry;
using Capacitor.Cli.Core.Telemetry.Catalog;

namespace Capacitor.App.Services;

/// <summary>The login state the app's telemetry reports, from the local token file only: a request on the start path
/// would make launch wait on the network.</summary>
internal static class DesktopTelemetryLogin {
    /// <summary>Whether the profile holds a token; an unreadable file reads as not logged in.</summary>
    public static async Task<bool> LoggedInAsync(TokenStore tokens, string? profile) {
        try {
            return profile is not null && await tokens.LoadForProfileAsync(profile).ConfigureAwait(false) is not null;
        } catch {
            return false;
        }
    }

    /// <summary>The wizard connected a server after start: later events carry its org, edition and login state.
    /// The telemetry host stays as the process started with it.</summary>
    public static async Task RetargetAsync(
            CliTelemetry telemetry, TokenStore tokens, string? profile, string? serverUrl, TelemetryEdition edition) {
        try {
            telemetry.Retarget(serverUrl, edition, await LoggedInAsync(tokens, profile).ConfigureAwait(false));
        } catch { /* ignored */ }
    }
}
