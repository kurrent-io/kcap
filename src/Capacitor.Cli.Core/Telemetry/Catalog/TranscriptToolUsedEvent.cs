using System.Text.Json.Nodes;

namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <param name="Result">A find's outcome: <see cref="EventResult.Success"/> or <see cref="EventResult.Empty"/>; null for a bookmark.</param>
public sealed record TranscriptToolUsedEvent(TranscriptTool Tool, ActionVia Via, EventResult? Result) : ITelemetryEvent {
    public static readonly EventSpec Spec = new(
        "transcript_tool_used",
        Question: "Are find-in-chat and bookmarks worth keeping?",
        Sources: "desktop",
        Fires: "A find with a query closes, or a bookmark is added.",
        MustNotFire: "Per keystroke, on an empty find, or on removing a bookmark.",
        Properties: [
            CatalogProperties.Enum<TranscriptTool>("tool", "The tool used.", t => t.Wire()),
            CatalogProperties.Enum<ActionVia>("via", "`keyboard` for find; `button` or `menu` for a bookmark.", v => v.Wire()),
            new("result", PropertyKind.Enum, ["success", "empty"], Description: "Whether the find matched anything; absent for a bookmark."),
        ],
        Volume: "0–10 per device per day.",
        ReadBy: "Desktop feature use.");

    public string Name => Spec.Name;

    public JsonObject Properties() {
        var props = new JsonObject {
            ["tool"] = Tool.Wire(),
            ["via"]  = Via.Wire(),
        };
        if (Result is { } result) props["result"] = result.Wire();
        return props;
    }
}
