using Capacitor.Cli.Core.Config;
using Capacitor.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Telemetry;

/// <summary>
/// What a process knows about telemetry before it builds a facade: which command it is running,
/// which server decides the organization group, which host the join's first hop targets, and
/// whether the desktop app spawned it.
///
/// <para>Carrying suppression as a value is what lets a second facade in the same process honour
/// it. <see cref="FromEnvironment"/> REMOVES the marker so nothing this process spawns can observe
/// it, which also means nothing can re-read it — an MCP server re-deriving its own startup with
/// <c>this with { Command = "mcp-server" }</c> inherits the decision instead of re-taking it.</para>
/// </summary>
/// <param name="Unsaved">What the run does while no choice is saved and no environment variable decides.</param>
public sealed record TelemetryStartup(
        string Command, string? ServerUrl, string SignupUrl, bool Suppressed, bool Debug, string Source = TelemetryStartup.CliSource,
        UnsavedConsent Unsaved = UnsavedConsent.Share) {
    /// <summary>The PostHog host this run sends to: the profile's <c>hosts.telemetry</c>, the default otherwise.</summary>
    public string Endpoint { get; init; } = HostsSettings.DefaultTelemetry;

    public TelemetryEdition Edition { get; init; } = TelemetryEdition.None;

    /// <summary>Active CLI/desktop profile name, used to locate local credentials for signed-in relay.</summary>
    public string? ProfileName { get; init; }

    public const string CliSource     = "cli";
    public const string DesktopSource = "desktop";

    /// <summary>The desktop app's own facade: its events carry the <c>desktop</c> source, its disclosure is
    /// shown on screen, and its eager captures flush off the calling thread.</summary>
    public static TelemetryStartup ForDesktopApp(
            string? serverUrl, string signupUrl, UnsavedConsent unsaved = UnsavedConsent.Share,
            string? endpoint = null, TelemetryEdition edition = TelemetryEdition.None) =>
        new("app", serverUrl, signupUrl, Suppressed: false,
            Debug: Environment.GetEnvironmentVariable("KCAP_TELEMETRY_DEBUG") == "1", DesktopSource, unsaved) {
            Endpoint = endpoint ?? HostsSettings.DefaultTelemetry,
            Edition  = edition,
        };

    /// <summary>
    /// The app-spawned-child marker: consumed for telemetry suppression and removed from the
    /// process environment before command dispatch, so nothing this process spawns (a detached
    /// daemon, hosted children) can observe it. Never touches the user's own KCAP_TELEMETRY choice.
    /// </summary>
    public const string SpawnNoTelemetryVar = "KCAP_APP_SPAWN_NO_TELEMETRY";

    public static TelemetryStartup FromEnvironment(string command, string? serverUrl, string signupUrl) {
        var debug = Environment.GetEnvironmentVariable("KCAP_TELEMETRY_DEBUG") == "1";

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(SpawnNoTelemetryVar)))
            return new TelemetryStartup(command, serverUrl, signupUrl, Suppressed: false, debug);

        Environment.SetEnvironmentVariable(SpawnNoTelemetryVar, null);

        return new TelemetryStartup(command, serverUrl, signupUrl, Suppressed: true, debug);
    }
}
