using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Telemetry;

public static class ServerEditions {
    /// <summary>The edition of the server a run talks to: the local installation, a <c>*.kcap.ai</c> tenant, any
    /// other server, or none.</summary>
    public static TelemetryEdition For(string? serverUrl, LocalEndpoints local) =>
        string.IsNullOrWhiteSpace(serverUrl)                        ? TelemetryEdition.None
      : local.Classify(serverUrl) is LocalEndpointClass.Local     ? TelemetryEdition.Local
      : PostHogPayload.OrgGroup(serverUrl) is not null            ? TelemetryEdition.Cloud
      : TelemetryEdition.SelfHosted;
}
