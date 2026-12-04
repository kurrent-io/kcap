using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

public sealed record SetupEditionChosenEvent(SetupEditionChoice Edition) : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "setup_edition_chosen",
        Question: "Which edition do people pick?",
        Sources: "cli, desktop",
        Fires: "An edition is picked, again after Back.",
        MustNotFire: "Without a picker shown.",
        Properties: [CatalogProperties.Enum<SetupEditionChoice>("edition_choice", "The edition picked.", c => c.Wire())],
        Volume: "< 1 per device per day.",
        ReadBy: "Edition choice.");

    public string Name => Spec.Name;

    public JsonObject Properties() => new() { ["edition_choice"] = Edition.Wire() };
}
