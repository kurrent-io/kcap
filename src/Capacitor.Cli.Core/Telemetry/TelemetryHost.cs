namespace Capacitor.Cli.Core.Telemetry;

/// <summary>Where a run happens: a dev build or a CI run sends nothing, whatever was chosen, unless
/// KCAP_TELEMETRY turns it on.</summary>
public readonly record struct TelemetryHost(bool DevBuild, bool Ci) {
    /// <summary>A released build outside CI, where only the user's choice decides.</summary>
    public static TelemetryHost Release => default;

    /// <summary>This process's own build and environment.</summary>
    public static TelemetryHost Current() => new(TelemetryEnvironment.IsDevBuild(), TelemetryEnvironment.IsCi());
}
