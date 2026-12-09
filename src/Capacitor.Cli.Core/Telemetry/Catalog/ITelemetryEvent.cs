using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>One event of the catalog, as the facade captures it.</summary>
public interface ITelemetryEvent {
    string Name { get; }

    JsonObject Properties();
}
