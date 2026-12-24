using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Capacitor.Cli.Export;

internal static class OpenAiMessagesExporter {
    public static IReadOnlyList<JsonObject> ConvertTree(JsonObject trajectory) {
        var rows = new List<JsonObject>();
        Add(trajectory);
        return rows;

        void Add(JsonObject current) {
            rows.Add(Convert(current));
            if (current["subagent_trajectories"] is not JsonArray children) return;
            foreach (var child in children.OfType<JsonObject>()) Add(child);
        }
    }

    internal static JsonObject Convert(JsonObject trajectory) {
        var projected = new List<ProjectedMessage>();
        var sequence = 0;
        foreach (var node in (JsonArray)trajectory["steps"]!) {
            if (node is not JsonObject step) throw new JsonException("Invalid trajectory step.");
            AddStep(step, projected, ref sequence);
        }
        if (projected.Count == 0) throw new JsonException("Trajectory has no exportable messages.");
        if (!projected.Any(message => message.Message["role"]?.GetValue<string>() == "assistant"))
            throw new JsonException("Trajectory has no assistant message.");

        IEnumerable<ProjectedMessage> ordered = projected.All(message => message.EventNumber is not null)
            ? projected.OrderBy(message => message.EventNumber).ThenBy(message => message.Sequence)
            : projected;
        var messages = new JsonArray();
        foreach (var message in ordered) messages.Add((JsonNode)message.Message);
        return new JsonObject { ["messages"] = messages };
    }

    static void AddStep(JsonObject step, List<ProjectedMessage> messages, ref int sequence) {
        var source = AtifExporter.Text(step, "source") ?? throw new JsonException("Trajectory step has no source.");
        if (source is not ("system" or "user" or "agent")) throw new JsonException($"Invalid trajectory step source '{source}'.");
        var content = AtifExporter.Text(step, "message") ?? "";
        var reasoning = AtifExporter.Text(step, "reasoning_content");
        if (string.IsNullOrEmpty(reasoning)) reasoning = null;
        var calls = step["tool_calls"] as JsonArray;
        var results = step["observation"]?["results"] as JsonArray;
        if (content.Length == 0 && reasoning is null && (calls is null || calls.Count == 0) && (results is null || results.Count == 0)) return;
        if (reasoning is not null && source != "agent") throw new JsonException("Reasoning belongs to an agent step.");
        if ((calls is { Count: > 0 } || results is { Count: > 0 }) && source != "agent")
            throw new JsonException("Tool calls and results belong to an agent step.");

        var message = new JsonObject {
            ["role"] = source == "agent" ? "assistant" : source,
            ["content"] = content
        };
        if (reasoning is not null) message["reasoning_content"] = reasoning;
        var callIds = new HashSet<string>(StringComparer.Ordinal);
        if (calls is { Count: > 0 }) {
            var converted = new JsonArray();
            foreach (var node in calls) {
                if (node is not JsonObject call) throw new JsonException("Invalid tool call.");
                var id = AtifExporter.Text(call, "tool_call_id") ?? throw new JsonException("Tool call has no id.");
                var name = AtifExporter.Text(call, "function_name") ?? throw new JsonException("Tool call has no function name.");
                if (call["arguments"] is not JsonObject arguments) throw new JsonException("Tool arguments must be an object.");
                if (!callIds.Add(id)) throw new JsonException($"Duplicate tool call id: {id}.");
                converted.Add((JsonNode)new JsonObject {
                    ["id"] = id,
                    ["type"] = "function",
                    ["function"] = new JsonObject {
                        ["name"] = name,
                        ["arguments"] = arguments.ToJsonString()
                    }
                });
            }
            message["tool_calls"] = converted;
        }
        messages.Add(new ProjectedMessage(EventNumber(step), sequence++, message));

        if (results is null) return;
        foreach (var node in results) {
            if (node is not JsonObject result) throw new JsonException("Invalid tool result.");
            var id = AtifExporter.Text(result, "source_call_id") ?? throw new JsonException("Tool result has no source call id.");
            if (!callIds.Contains(id)) throw new JsonException($"Tool result has no preceding call: {id}.");
            var toolMessage = new JsonObject {
                ["role"] = "tool",
                ["tool_call_id"] = id,
                ["content"] = AtifExporter.Text(result, "content") ?? ""
            };
            messages.Add(new ProjectedMessage(EventNumber(result), sequence++, toolMessage));
        }
    }

    static long? EventNumber(JsonObject owner) =>
        owner["extra"]?["kcap"]?["event_number"] is JsonValue value
            ? value.TryGetValue<long>(out var number) ? number
            : value.TryGetValue<string>(out var text) && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number) ? number
            : null
            : null;

    readonly record struct ProjectedMessage(long? EventNumber, int Sequence, JsonObject Message);
}
