using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>Named apart from the <c>Capacitor.Cli.Core.FirstRun</c> namespace, which would shadow a <c>FirstRun</c> type.</summary>
public sealed record FirstRunEvent : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "first_run",
        Question: "How many new devices install kcap, per edition and OS?",
        Sources: "cli, desktop",
        Fires: "Once per device, when the usage-data notice is shown.",
        MustNotFire: "From an MCP server, an app-spawned child, or while a usage-data choice is pending.",
        Properties: [],
        Volume: "One per device, ever.",
        ReadBy: "Install and activation insights.");

    public string Name => Spec.Name;

    public JsonObject Properties() => new();
}
