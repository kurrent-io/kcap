using System.Text.Json;

namespace Capacitor.Models.Transcripts.Harness.Kiro;

/// A line of a KAS session's <c>messages.jsonl</c>: <c>{"id","timestamp","payload":{"type",…}}</c>. What is stored
/// is its user prompts, assistant replies, tool calls and tool results, and each turn's usage summary; reasoning
/// is kept encrypted and is not.
public static class KiroKasLine {
    public static JsonElement? Payload(JsonElement root) => root.Obj("payload");

    public static bool IsStored(JsonElement payload) => payload.Str("type") switch {
        "user"                       => UserText(payload) is not null,
        "assistant"                  => ReplyText(payload) is not null,
        "tool_call" or "tool_result" => payload.Str("toolCallId") is { Length: > 0 },
        "usage_summary"              => TurnId(payload) is not null && TurnUsage(payload) is not null,
        _                            => false,
    };

    public static string? TurnId(JsonElement payload) =>
        payload.Str("type") == "usage_summary" ? payload.Str("turnId") ?? payload.Str("executionId") : null;

    /// A turn's credits, summed over its credit-metered summaries, and its context fill in percent.
    public static KiroUsageBackfill? TurnUsage(JsonElement payload) {
        if (payload.Str("type") != "usage_summary") return null;

        var credits = Credits(payload);
        var fill    = Number(payload.Obj("contextBreakdown")?.Obj("window")?.Prop("usagePercentage"));

        return credits is null && fill is null ? null : new KiroUsageBackfill { Credits = credits ?? 0, ContextUsagePercentage = fill };
    }

    /// The credits a turn was billed, from the summaries KAS logs with the turn and reports over ACP alike.
    public static double? Credits(JsonElement turn) {
        double? credits = null;
        if (turn.Arr("promptTurnSummaries") is { } summaries) {
            foreach (var summary in summaries.EnumerateArray())
                if (summary.Str("unit") == "credit" && Number(summary.Prop("usage")) is { } used) credits = (credits ?? 0) + used;
        }

        return credits;
    }

    static double? Number(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.Number } v && v.TryGetDouble(out var d) ? d : null;

    public static string? UserText(JsonElement payload) =>
        payload.Str("type") == "user" && payload.Str("content") is { Length: > 0 } text ? text : null;

    public static string? ReplyText(JsonElement payload) =>
        payload.Str("type") == "assistant" && payload.Str("operationType") != "Reasoning" && payload.Str("content") is { Length: > 0 } text
            ? text
            : null;
}
