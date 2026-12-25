using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Capacitor.Cli.Export;

internal static class AtifIntegrity {
    public static void Validate(JsonObject trajectory) {
        var allCalls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in ((JsonArray)trajectory["steps"]!).OfType<JsonObject>()) {
            if (AtifExporter.Text(step, "timestamp") is { } timestamp &&
                !DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                throw new JsonException("Redaction invalidated an ATIF timestamp.");
            var stepCalls = new HashSet<string>(StringComparer.Ordinal);
            if (step["tool_calls"] is JsonArray calls) {
                foreach (var call in calls.OfType<JsonObject>()) {
                    var id = AtifExporter.Text(call, "tool_call_id");
                    if (string.IsNullOrEmpty(id) || !allCalls.Add(id)) throw new JsonException("Redaction made tool call ids ambiguous.");
                    stepCalls.Add(id);
                }
            }
            if (step["observation"]?["results"] is JsonArray results) {
                foreach (var result in results.OfType<JsonObject>()) {
                    if (AtifExporter.Text(result, "source_call_id") is { } id && !stepCalls.Contains(id))
                        throw new JsonException("Redaction broke a tool result reference.");
                }
            }
        }
        if (trajectory["subagent_trajectories"] is not JsonArray children) return;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in children.OfType<JsonObject>()) {
            var id = AtifExporter.Text(child, "trajectory_id");
            if (string.IsNullOrEmpty(id) || !ids.Add(id)) throw new JsonException("Redaction made subagent trajectory ids ambiguous.");
            Validate(child);
        }
    }
}
