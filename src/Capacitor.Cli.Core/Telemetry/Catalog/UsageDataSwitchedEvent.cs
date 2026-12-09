using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

public sealed record UsageDataSwitchedEvent(UsageDataState State, UsageDataVia Via) : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "usage_data_switched",
        Question: "How many people switch usage data off or back on, and from where?",
        Sources: "cli, desktop",
        Fires: "A user switches usage data off (sent on its own as usage data stops, carrying nothing captured before it) or back on (sent first after it resumes).",
        MustNotFire: "For environment switches (DO_NOT_TRACK, KCAP_TELEMETRY, CI, dev builds), when the state does not change, or when telemetry was already off.",
        Properties: [
            CatalogProperties.Enum<UsageDataState>("state", "What usage data was switched to.", s => s.Wire()),
            CatalogProperties.Enum<UsageDataVia>("via", "Where it was switched.", v => v.Wire()),
        ],
        Volume: "< 1 per device per month.",
        ReadBy: "Usage-data consent dashboard tile.");

    public string Name => Spec.Name;

    public JsonObject Properties() => new() { ["state"] = State.Wire(), ["via"] = Via.Wire() };
}
