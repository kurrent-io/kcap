using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

public sealed record SetupEditionOfferedEvent : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "setup_edition_offered",
        Question: "Denominator for the edition choice.",
        Sources: "cli, desktop",
        Fires: "The edition picker is shown, once per run.",
        MustNotFire: "When the edition came from a flag or an existing profile.",
        Properties: [],
        Volume: "< 1 per device per day.",
        ReadBy: "Edition choice.");

    public string Name => Spec.Name;

    public JsonObject Properties() => new();
}
