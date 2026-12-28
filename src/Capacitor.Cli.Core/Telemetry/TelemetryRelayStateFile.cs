namespace Capacitor.Cli.Core.Telemetry;

/// <summary>On-disk shape of <c>telemetry-relay.json</c>: tracks which servers have linked this device's anonymous id
/// and caches short-lived 404/405 unsupported markers for older servers.</summary>
public sealed record TelemetryRelayStateFile(
    Dictionary<string, string>?         LinkedDevices    = null,
    Dictionary<string, DateTimeOffset>? UnsupportedUntil = null
);
