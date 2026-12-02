using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

public sealed record AppOpenedEvent(bool IsColdStart, AppOpenEntry Entry) : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "app_opened",
        Question: "How many people use the desktop app day to day, and how do they get back to it?",
        Sources: "desktop",
        Fires: "The main window comes to the front after being hidden or closed, or on its first show.",
        MustNotFire: "When the window is already visible.",
        Properties: [
            CatalogProperties.Bool("is_cold_start", "Whether this is the window's first show since the app started."),
            CatalogProperties.Enum<AppOpenEntry>("entry", "What brought the window to the front.", e => e.Wire()),
        ],
        Volume: "1–10 per device per day.",
        ReadBy: "Desktop active use.");

    public string Name => Spec.Name;

    public JsonObject Properties() => new() {
        ["is_cold_start"] = IsColdStart,
        ["entry"]         = Entry.Wire(),
    };
}
