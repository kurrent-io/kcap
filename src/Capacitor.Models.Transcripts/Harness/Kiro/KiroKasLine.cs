using System.Text.Json;

namespace Capacitor.Models.Transcripts.Harness.Kiro;

/// A line of a KAS session's <c>messages.jsonl</c>: <c>{"id","timestamp","payload":{"type",…}}</c>. The conversation
/// is its user prompts, assistant replies, tool calls and tool results; reasoning is stored encrypted and is not.
public static class KiroKasLine {
    public static JsonElement? Payload(JsonElement root) => root.Obj("payload");

    public static bool IsConversation(JsonElement payload) => payload.Str("type") switch {
        "user"                       => UserText(payload) is not null,
        "assistant"                  => ReplyText(payload) is not null,
        "tool_call" or "tool_result" => payload.Str("toolCallId") is { Length: > 0 },
        _                            => false,
    };

    public static string? UserText(JsonElement payload) =>
        payload.Str("type") == "user" && payload.Str("content") is { Length: > 0 } text ? text : null;

    public static string? ReplyText(JsonElement payload) =>
        payload.Str("type") == "assistant" && payload.Str("operationType") != "Reasoning" && payload.Str("content") is { Length: > 0 } text
            ? text
            : null;
}
