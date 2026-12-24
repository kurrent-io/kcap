using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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

        IEnumerable<ProjectedMessage> ordered = projected.All(message => message.EventNumber is not null)
            ? projected.OrderBy(message => message.EventNumber).ThenBy(message => message.Sequence)
            : projected;
        var messages = new JsonArray();
        JsonObject? pendingAssistant = null;
        foreach (var item in ordered) {
            if (item.Message["role"]?.GetValue<string>() == "assistant") {
                pendingAssistant ??= new JsonObject { ["role"] = "assistant", ["content"] = null };
                MergeAssistant(pendingAssistant, item.Message);
                continue;
            }
            FlushAssistant();
            messages.Add((JsonNode)item.Message);
        }
        FlushAssistant();

        if (!messages.OfType<JsonObject>().Any(message => message["role"]?.GetValue<string>() == "assistant"))
            throw new JsonException("Trajectory has no assistant message.");
        ValidateToolSequence(messages);
        var tools = BuildTools(messages);
        var row = new JsonObject { ["messages"] = messages };
        if (tools is not null) row["tools"] = tools;
        return row;

        void FlushAssistant() {
            if (pendingAssistant is null) return;
            if (AtifExporter.Text(pendingAssistant, "content") is null && pendingAssistant["tool_calls"] is null)
                throw new JsonException("Assistant message has no content or tool calls.");
            messages.Add((JsonNode)pendingAssistant);
            pendingAssistant = null;
        }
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

    static void MergeAssistant(JsonObject target, JsonObject source) {
        var reasoning = AtifExporter.Text(source, "reasoning_content");
        var content = AtifExporter.Text(source, "content") ?? "";
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(reasoning)) parts.Add($"<think>\n{reasoning}\n</think>");
        if (!string.IsNullOrEmpty(content)) parts.Add(content);
        if (parts.Count > 0) {
            var piece = string.Join("\n\n", parts);
            var existing = AtifExporter.Text(target, "content");
            target["content"] = string.IsNullOrEmpty(existing) ? piece : $"{existing}\n\n{piece}";
        }
        if (source["tool_calls"] is not JsonArray calls) return;
        if (target["tool_calls"] is not JsonArray existingCalls) {
            target["tool_calls"] = existingCalls = new JsonArray();
        }
        foreach (var call in calls) existingCalls.Add(call!.DeepClone());
    }

    static void ValidateToolSequence(JsonArray messages) {
        if (messages[^1]?["role"]?.GetValue<string>() != "assistant")
            throw new JsonException("OpenAI training row must end with an assistant message.");
        for (var i = 0; i < messages.Count;) {
            var message = messages[i] as JsonObject ?? throw new JsonException("Invalid OpenAI message.");
            var role = message["role"]?.GetValue<string>();
            if (role == "tool")
                throw new JsonException("OpenAI tool replies must immediately follow the calling assistant message.");
            if (role != "assistant") {
                i++;
                continue;
            }
            var calls = message["tool_calls"] as JsonArray;
            if (calls is null || calls.Count == 0 || i == messages.Count - 1) {
                i++;
                continue;
            }
            var expected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var call in calls.OfType<JsonObject>()) {
                var id = AtifExporter.Text(call, "id") ?? throw new JsonException("Tool call has no id.");
                expected.Add(id);
            }
            var actual = new HashSet<string>(StringComparer.Ordinal);
            var j = i + 1;
            while (j < messages.Count) {
                var next = messages[j] as JsonObject ?? throw new JsonException("Invalid OpenAI message.");
                if (next["role"]?.GetValue<string>() != "tool") break;
                var id = AtifExporter.Text(next, "tool_call_id") ?? throw new JsonException("Tool result has no call id.");
                if (!actual.Add(id)) throw new JsonException($"Duplicate tool result for call id: {id}.");
                j++;
            }
            if (!expected.SetEquals(actual))
                throw new JsonException("OpenAI tool replies must immediately follow the calling assistant message and cover each tool call.");
            i = j;
        }
    }

    static JsonArray? BuildTools(JsonArray messages) {
        var calls = new List<(JsonObject Function, string Name)>();
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages.OfType<JsonObject>()) {
            if (message["tool_calls"] is not JsonArray toolCalls) continue;
            foreach (var call in toolCalls.OfType<JsonObject>()) {
                var function = call["function"] as JsonObject ?? throw new JsonException("Tool call has no function.");
                var name = AtifExporter.Text(function, "name") ?? throw new JsonException("Tool call has no function name.");
                calls.Add((function, name));
                if (seen.Add(name)) names.Add(name);
            }
        }
        if (names.Count == 0) return null;

        var used = names.Where(IsValidToolName).ToHashSet(StringComparer.Ordinal);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in names)
            aliases[name] = IsValidToolName(name) ? name : ToolAlias(name, used);
        foreach (var (function, name) in calls) function["name"] = aliases[name];

        var tools = new JsonArray();
        foreach (var name in names) {
            tools.Add((JsonNode)new JsonObject {
                ["type"] = "function",
                ["function"] = new JsonObject {
                    ["name"] = aliases[name],
                    ["parameters"] = new JsonObject {
                        ["type"] = "object",
                        ["properties"] = new JsonObject()
                    }
                }
            });
        }
        return tools;
    }

    static string ToolAlias(string name, HashSet<string> used) {
        var hash = System.Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name))).ToLowerInvariant();
        var candidate = $"tool_{hash[..16]}";
        if (used.Add(candidate)) return candidate;
        for (var suffix = 2; ; suffix++) {
            candidate = $"tool_{hash[..16]}_{suffix}";
            if (used.Add(candidate)) return candidate;
        }
    }

    static bool IsValidToolName(string name) =>
        name.Length is > 0 and <= 64 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    static long? EventNumber(JsonObject owner) =>
        owner["extra"]?["kcap"]?["event_number"] is JsonValue value
            ? value.TryGetValue<long>(out var number) ? number
            : value.TryGetValue<string>(out var text) && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number) ? number
            : null
            : null;

    readonly record struct ProjectedMessage(long? EventNumber, int Sequence, JsonObject Message);
}
