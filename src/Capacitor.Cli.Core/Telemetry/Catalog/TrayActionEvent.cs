using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

public sealed record TrayActionEvent(TrayActionKind Action) : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "tray_action",
        Question: "Is the tray menu used, and for what?",
        Sources: "desktop",
        Fires: "A tray menu item is chosen.",
        MustNotFire: "On the tray icon click; that is `app_opened`.",
        Properties: [
            CatalogProperties.Enum<TrayActionKind>("action", "The menu item chosen.", a => a.Wire()),
        ],
        Volume: "0–5 per device per day.",
        ReadBy: "Desktop feature use.");

    public string Name => Spec.Name;

    public JsonObject Properties() => new() { ["action"] = Action.Wire() };
}
