using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <param name="AlreadyRunning">The daemon was enabled before the run and setup changed nothing.</param>
public sealed record SetupDaemonFinishedEvent(EventResult Result, bool AlreadyRunning, DaemonErrorKind? ErrorKind) : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "setup_daemon_finished",
        Question: "Does the wizard get the daemon running?",
        Sources: "desktop",
        Fires: "The wizard's daemon step settles.",
        MustNotFire: "Outside the wizard.",
        Properties: [
            CatalogProperties.Result("Whether the daemon came up enabled."),
            CatalogProperties.Bool("already_running", "Whether it was enabled before setup and setup changed nothing."),
            CatalogProperties.Enum<DaemonErrorKind>("error_kind", "The state the wizard left an unsatisfied daemon in.", k => k.Wire()),
        ],
        Volume: "< 1 per device per day.",
        ReadBy: "Wizard step funnel.");

    public string Name => Spec.Name;

    public JsonObject Properties() {
        var props = new JsonObject {
            ["result"]          = Result.Wire(),
            ["already_running"] = AlreadyRunning,
        };
        if (ErrorKind is { } kind) props["error_kind"] = kind.Wire();
        return props;
    }
}
