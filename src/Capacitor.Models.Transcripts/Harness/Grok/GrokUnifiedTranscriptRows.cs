using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Models.Transcripts.Harness.Cursor;

namespace Capacitor.Models.Transcripts.Harness.Grok;

/// <summary>Converts the agent-host JSONL into the Grok ACP rows both kcap and the server already accept.</summary>
public static class GrokUnifiedTranscriptRows {
    public static IEnumerable<string> Convert(string line, int lineNumber, string sessionId) {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line); }
        catch (JsonException) { yield break; }
        using (doc) {
            var root = doc.RootElement;
            if (!root.IsObject || root.Obj("message")?.Arr("content") is not { } blocks) yield break;

            var role = root.Str("role");
            var rowId = TranscriptIds.GrokLineEventId(lineNumber, line);
            var index = 0;
            foreach (var block in blocks.EnumerateArray()) {
                var blockIndex = index++;
                if (!block.IsObject || Update(role, block) is not { } update) continue;

                yield return new JsonObject {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "session/update",
                    ["params"] = new JsonObject {
                        ["sessionId"] = sessionId,
                        ["_meta"] = new JsonObject { ["eventId"] = $"agent-host:{sessionId}:{rowId}:{blockIndex}" },
                        ["update"] = update,
                    },
                }.ToJsonString();
            }
        }
    }

    static JsonObject? Update(string? role, JsonElement block) => (role, block.Str("type")) switch {
        ("user", "text") => TextUpdate("user_message_chunk", CursorUserQuery.Parse(block.Str("text")).Query),
        ("assistant", "text") => TextUpdate("agent_message_chunk", block.Str("text")),
        ("assistant", "thinking") => TextUpdate("agent_thought_chunk", block.Str("thinking")),
        ("assistant", "tool_use") when block.Str("id") is { Length: > 0 } id => new JsonObject {
            ["sessionUpdate"] = "tool_call",
            ["toolCallId"] = id,
            ["title"] = block.Str("name"),
            ["rawInput"] = Node(block, "input"),
        },
        ("user", "tool_result") when block.Str("tool_use_id") is { Length: > 0 } id => ToolResultUpdate(block, id),
        _ => null,
    };

    static JsonNode? Node(JsonElement block, string name) =>
        block.Prop(name) is { } value ? JsonNode.Parse(value.GetRawText()) : null;

    static JsonObject ToolResultUpdate(JsonElement block, string id) {
        var update = new JsonObject {
            ["sessionUpdate"] = "tool_call_update",
            ["toolCallId"] = id,
            ["status"] = block.Prop("is_error") is { ValueKind: JsonValueKind.True } ? "failed" : "completed",
        };
        string[] texts = block.Str("content") is { } text ? [text]
            : block.Arr("content") is { } content ? content.EnumerateArray()
                .Where(b => b.IsObject && b.Str("type") == "text").Select(b => b.Str("text")).OfType<string>().ToArray()
            : [];

        if (texts.Length == 0) {
            update["rawOutput"] = Node(block, "content");
        } else {
            update["content"] = new JsonArray(texts.Select(t => (JsonNode)new JsonObject {
                ["type"] = "content", ["content"] = new JsonObject { ["type"] = "text", ["text"] = t },
            }).ToArray());
        }
        return update;
    }

    static JsonObject? TextUpdate(string kind, string? text) => string.IsNullOrEmpty(text) ? null : new() {
        ["sessionUpdate"] = kind,
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
    };
}
