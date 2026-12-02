using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <param name="IsOwn">Null while the server has not said whose session it is.</param>
public sealed record AgentAttachedEvent(AgentOpenOrigin Origin, bool? IsOwn, bool IsLive, AgentVendor Vendor, AgentEntry Entry)
    : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "agent_attached",
        Question: "Do people use the app to watch and steer agents, their own or others'?",
        Sources: "desktop",
        Fires: "A session is opened in the app.",
        MustNotFire: "When it is already open, on reconnect, or on the lane hand-off.",
        Properties: [
            CatalogProperties.Enum<AgentOpenOrigin>("origin", "Where the session runs.", o => o.Wire()),
            CatalogProperties.Bool("is_own", "Whether the session belongs to the signed-in account; absent while unknown."),
            CatalogProperties.Bool("is_live", "Whether the session is still running."),
            CatalogProperties.Enum<AgentVendor>("vendor", "The coding agent, by the vendor id a daemon advertises.", v => v.Wire()),
            CatalogProperties.Enum<AgentEntry>("entry", "Where the session was opened from.", e => e.Wire()),
        ],
        Volume: "1–20 per device per day.",
        ReadBy: "Desktop feature use.");

    public string Name => Spec.Name;

    public JsonObject Properties() {
        var props = new JsonObject {
            ["origin"]  = Origin.Wire(),
            ["is_live"] = IsLive,
            ["vendor"]  = Vendor.Wire(),
            ["entry"]   = Entry.Wire(),
        };
        if (IsOwn is { } own) props["is_own"] = own;
        return props;
    }
}
