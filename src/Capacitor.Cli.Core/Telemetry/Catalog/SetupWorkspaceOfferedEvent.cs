using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

public sealed record SetupWorkspaceOfferedEvent : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "setup_workspace_offered",
        Question: "Denominator for creating a workspace.",
        Sources: "cli",
        Fires: "Setup offers to create a workspace.",
        MustNotFire: "—",
        Properties: [],
        Volume: "< 1 per device per day.",
        ReadBy: "Workspace creation.");

    public string Name => Spec.Name;

    public JsonObject Properties() => new();
}
