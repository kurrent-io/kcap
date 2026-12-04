using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <param name="Edition">Null leaves the shared <c>edition</c>, the server the process started against, in place.</param>
/// <param name="Duration">Null when no start was seen in this process.</param>
public sealed record SetupFinishedEvent(
        EventResult Result, TelemetryEdition? Edition, SetupStep? Step, int AgentsConfigured, DurationBucket? Duration)
    : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "setup_finished",
        Question: "How does setup end, where, and how long does it take?",
        Sources: "cli, desktop",
        Fires: "`kcap setup` exits however it exits; the wizard closes.",
        MustNotFire: "Twice for one run.",
        Properties: [
            CatalogProperties.Result("How setup ended: a wizard closed before its last page is `cancelled`."),
            CatalogProperties.Enum<TelemetryEdition>("edition", "The edition of the server setup ended on.", e => e.Wire()),
            CatalogProperties.Enum<SetupStep>("step", "The wizard page it closed on (desktop).", s => s.Wire()),
            new("agents_configured", PropertyKind.Int, Min: 0, Max: 50, Description: "How many coding agents setup connected."),
            CatalogProperties.Duration("How long setup took from its start."),
        ],
        Volume: "< 1 per device per day.",
        ReadBy: "Install and setup funnel.");

    public string Name => Spec.Name;

    public JsonObject Properties() {
        var props = new JsonObject {
            ["result"]            = Result.Wire(),
            ["agents_configured"] = AgentsConfigured,
        };
        if (Edition is { } edition) props["edition"] = edition.Wire();
        if (Step is { } step) props["step"] = step.Wire();
        if (Duration is { } duration) props["duration_bucket"] = duration.Wire();
        return props;
    }
}
