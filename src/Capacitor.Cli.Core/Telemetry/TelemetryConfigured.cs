using Capacitor.Cli.Core.Config;

namespace Capacitor.Cli.Core.Telemetry;

/// <summary>
/// The <c>telemetry</c> key device management set on the active profile. The user's own choice is
/// machine-wide in <c>telemetry.json</c>, never per profile, so a <c>telemetry</c> in their config.json
/// is not read.
/// </summary>
public readonly record struct TelemetryConfigured(bool? Managed) {
    public static TelemetryConfigured From(ConfigRoot config) {
        try {
            var managed = config.Managed.Load();
            if (managed.IsEmpty) return default;

            var effective = managed.Apply(ConfigMutator.LoadPure(AppConfig.GetConfigPath(config)));

            return managed.ManagesProfileKey(effective.ActiveName, "telemetry") ? new(effective.Active?.Telemetry) : default;
        } catch {
            // Telemetry must never throw to the NativeAOT runtime.
            return default;
        }
    }
}
