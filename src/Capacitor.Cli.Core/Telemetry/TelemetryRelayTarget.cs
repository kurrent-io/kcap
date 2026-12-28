namespace Capacitor.Cli.Core.Telemetry;

/// <summary>Authenticated server endpoint that receives relayed CLI or desktop usage-data batches.</summary>
public sealed record TelemetryRelayTarget(string ServerUrl, string AccessToken, string UserAgent);
