using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

public sealed record TabViewedEvent(SessionTab Tab, AgentOpenOrigin Origin) : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "tab_viewed",
        Question: "Which session tabs are used?",
        Sources: "desktop",
        Fires: "The user switches a session's tab.",
        MustNotFire: "On programmatic tab changes, or when the tab is already active.",
        Properties: [
            CatalogProperties.Enum<SessionTab>("tab", "The tab switched to.", t => t.Wire()),
            CatalogProperties.Enum<AgentOpenOrigin>("origin", "Where the session runs.", o => o.Wire()),
        ],
        Volume: "10–50 per device per day.",
        ReadBy: "Desktop feature use.");

    public string Name => Spec.Name;

    public JsonObject Properties() => new() {
        ["tab"]    = Tab.Wire(),
        ["origin"] = Origin.Wire(),
    };
}
