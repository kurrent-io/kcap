using Capacitor.Cli.Core.LocalEdition;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

public enum TelemetryEdition { Cloud, SelfHosted, Local, None }

public static class TelemetryEditions {
    /// <summary>The edition of the server a run talks to: the local installation, a <c>*.kcap.ai</c> tenant, any
    /// other server, or none.</summary>
    public static TelemetryEdition For(string? serverUrl, LocalEndpoints local) =>
        string.IsNullOrWhiteSpace(serverUrl)                        ? TelemetryEdition.None
      : local.Classify(serverUrl) is LocalEndpointClass.Local     ? TelemetryEdition.Local
      : PostHogPayload.OrgGroup(serverUrl) is not null            ? TelemetryEdition.Cloud
      : TelemetryEdition.SelfHosted;

    public static string Wire(this TelemetryEdition edition) => edition switch {
        TelemetryEdition.Cloud      => "cloud",
        TelemetryEdition.SelfHosted => "self_hosted",
        TelemetryEdition.Local      => "local",
        _                           => "none",
    };

    public static TelemetryEdition? FromWire(string? wire) =>
        Enum.GetValues<TelemetryEdition>().Select(e => (TelemetryEdition?)e).FirstOrDefault(e => e!.Value.Wire() == wire);
}
