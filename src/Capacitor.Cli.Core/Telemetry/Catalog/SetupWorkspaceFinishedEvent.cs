using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <param name="Duration">Null for a failure before anything was requested.</param>
public sealed record SetupWorkspaceFinishedEvent(EventResult Result, WorkspaceErrorKind? ErrorKind, DurationBucket? Duration)
    : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "setup_workspace_finished",
        Question: "Does creating a workspace work, and why not?",
        Sources: "cli",
        Fires: "Provisioning settles, including failures before the request.",
        MustNotFire: "—",
        Properties: [
            CatalogProperties.Result("Whether the workspace was created."),
            CatalogProperties.Enum<WorkspaceErrorKind>("error_kind", "Why it was not.", k => k.Wire()),
            CatalogProperties.Duration("How long provisioning took from the request."),
        ],
        Volume: "< 1 per device per day.",
        ReadBy: "Workspace creation.");

    public string Name => Spec.Name;

    public JsonObject Properties() {
        var props = new JsonObject { ["result"] = Result.Wire() };
        if (ErrorKind is { } kind) props["error_kind"] = kind.Wire();
        if (Duration is { } duration) props["duration_bucket"] = duration.Wire();
        return props;
    }
}
