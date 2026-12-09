using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

public sealed record SetupStepViewedEvent(SetupStep Step, StepEntry Entry, StepDirection Direction) : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "setup_step_viewed",
        Question: "Where in the wizard do people drop off?",
        Sources: "desktop",
        Fires: "A wizard page is shown.",
        MustNotFire: "Twice in a row for the same page.",
        Properties: [
            CatalogProperties.Enum<SetupStep>("step", "The page shown.", s => s.Wire()),
            CatalogProperties.Enum<StepEntry>("entry", "`restore` when the wizard opened on a page other than its first, else `nav`.", e => e.Wire()),
            CatalogProperties.Enum<StepDirection>("direction", "`back` when the page comes before the previous one, else `forward`.", d => d.Wire()),
        ],
        Volume: "< 10 per wizard run, once per page shown.",
        ReadBy: "Wizard step funnel.");

    public string Name => Spec.Name;

    public JsonObject Properties() => new() {
        ["step"]      = Step.Wire(),
        ["entry"]     = Entry.Wire(),
        ["direction"] = Direction.Wire(),
    };
}
