using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <param name="Value">Null for a setting that holds a number, a name or a list: those send the id alone.</param>
public sealed record SettingsChangedEvent(SettingId Setting, SettingValue? Value) : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "settings_changed",
        Question: "Which defaults do people change?",
        Sources: "desktop",
        Fires: "A setting is saved with a new value.",
        MustNotFire: "On opening Settings, on a save that changes nothing, or for the usage-data switch.",
        Properties: [
            CatalogProperties.Enum<SettingId>("setting", "The setting changed.", s => s.Wire()),
            CatalogProperties.Enum<SettingValue>("value", "The new value of a switch or a closed choice; absent otherwise.", v => v.Wire()),
        ],
        Volume: "< 1 per device per day.",
        ReadBy: "Desktop defaults.");

    public string Name => Spec.Name;

    public JsonObject Properties() {
        var props = new JsonObject { ["setting"] = Setting.Wire() };
        if (Value is { } value) props["value"] = value.Wire();
        return props;
    }
}
