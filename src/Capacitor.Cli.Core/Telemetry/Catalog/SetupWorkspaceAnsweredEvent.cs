using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

public sealed record SetupWorkspaceAnsweredEvent(WorkspaceChoice Choice) : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "setup_workspace_answered",
        Question: "Do people create one, decline, or point at an existing one?",
        Sources: "cli",
        Fires: "The offer is answered.",
        MustNotFire: "—",
        Properties: [CatalogProperties.Enum<WorkspaceChoice>("choice", "The answer.", c => c.Wire())],
        Volume: "< 1 per device per day.",
        ReadBy: "Workspace creation.");

    public string Name => Spec.Name;

    public JsonObject Properties() => new() { ["choice"] = Choice.Wire() };
}
