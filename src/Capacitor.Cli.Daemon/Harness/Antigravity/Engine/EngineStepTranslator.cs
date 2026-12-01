using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Models.Transcripts.Harness.Antigravity;

namespace Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

/// <summary>
/// Folds the engine's <c>StreamAgentStateUpdates</c> frames into the transcript envelopes the <c>agy</c> runtime
/// emits. A step is emitted once, when it first reaches a terminal status, under the type it ends with: a command
/// that is still running reads as a generic step and only becomes <c>RUN_COMMAND</c> when it finishes.
/// </summary>
internal sealed class EngineStepTranslator(string? model) {
    const string Prefix = "CORTEX_STEP_";

    readonly HashSet<uint>                   _emitted   = [];
    readonly HashSet<string>                 _usageSeen = [];
    readonly SortedDictionary<uint, PendingPermission> _pending = [];

    public IReadOnlyList<PendingPermission> PendingPermissions => [.. _pending.Values];

    public string? RunStatus { get; private set; }

    public IReadOnlyList<AcpEventEnvelope> Apply(JsonElement update) {
        if (update.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String)
            RunStatus = status.GetString();

        if (!update.TryGetProperty("mainTrajectoryUpdate", out var main)) return [];

        var envelopes = new List<AcpEventEnvelope>();
        if (main.TryGetProperty("stepsUpdate", out var steps)) ApplySteps(steps, envelopes);
        if (main.TryGetProperty("generatorMetadatasUpdate", out var generators)) ApplyUsage(generators, envelopes);

        return envelopes;
    }

    void ApplySteps(JsonElement stepsUpdate, List<AcpEventEnvelope> envelopes) {
        if (!stepsUpdate.TryGetProperty("indices", out var indices) || !stepsUpdate.TryGetProperty("steps", out var steps)) return;

        var step = steps.EnumerateArray().GetEnumerator();
        foreach (var indexElement in indices.EnumerateArray()) {
            if (!step.MoveNext()) return;
            if (!indexElement.TryGetUInt32(out var index)) continue;

            var status = Str(step.Current, "status");
            if (status == Prefix + "STATUS_WAITING") {
                TrackPermission(index, step.Current);
                continue;
            }

            _pending.Remove(index);
            if (status is not (Prefix + "STATUS_DONE" or Prefix + "STATUS_ERROR" or Prefix + "STATUS_CANCELED")) continue;
            if (!_emitted.Add(index)) continue;

            Emit(step.Current, status == Prefix + "STATUS_ERROR", envelopes);
        }
    }

    void TrackPermission(uint index, JsonElement step) {
        if (Obj(step, "requestedInteraction", "permission", "resource") is not { } resource) return;

        _pending[index] = new PendingPermission(index, Str(resource, "action") ?? "", Str(resource, "target") ?? "");
    }

    static void Emit(JsonElement step, bool errored, List<AcpEventEnvelope> envelopes) {
        var type = Str(step, "type")?.Replace(Prefix + "TYPE_", "");
        switch (type) {
            case "PLANNER_RESPONSE":
                Planner(step, envelopes);
                break;
            case "ERROR_MESSAGE":
                if ((Obj(step, "errorMessage", "error") ?? Obj(step, "error")) is { } error
                 && Str(error, "userErrorMessage") is { Length: > 0 } message)
                    envelopes.Add(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: message));
                break;
            case "RUN_COMMAND" or "VIEW_FILE" or "CODE_ACTION" or "MCP_TOOL" or "GENERIC":
                ToolResult(step, type, errored, envelopes);
                break;
        }
    }

    static void Planner(JsonElement step, List<AcpEventEnvelope> envelopes) {
        if (!step.TryGetProperty("plannerResponse", out var planner)) return;

        if (Str(planner, "response") is { Length: > 0 } text)
            envelopes.Add(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: text));

        if (!planner.TryGetProperty("toolCalls", out var calls) || calls.ValueKind != JsonValueKind.Array) return;

        foreach (var call in calls.EnumerateArray()) {
            if (Str(call, "name") is not { } name) continue;

            var (translated, input) = AntigravityToolNames.Translate(name, Str(call, "argumentsJson"));
            envelopes.Add(new AcpEventEnvelope(
                Kind: AcpEventKind.ToolCall,
                ToolCallId: Str(call, "id"),
                ToolName: translated,
                ToolInputJson: input));
        }
    }

    static void ToolResult(JsonElement step, string type, bool errored, List<AcpEventEnvelope> envelopes) {
        if (Obj(step, "metadata", "toolCall") is not { } call || Str(call, "id") is not { } id) return;

        var text = WithoutTimestampHeader(ResultText(step, type)
                                       ?? (Obj(step, "error") is { } error ? Str(error, "userErrorMessage") : null)
                                       ?? "");

        var failed = errored || (type == "RUN_COMMAND" && Obj(step, "runCommand") is { } run
                              && run.TryGetProperty("exitCode", out var code) && code.ValueKind == JsonValueKind.Number && code.GetInt64() != 0);

        envelopes.Add(new AcpEventEnvelope(Kind: AcpEventKind.ToolResult, ToolCallId: id, ToolResult: text, ToolIsError: failed));
    }

    // Each tool type carries its output under a payload named after the type; only commands and file views have been captured.
    static string? ResultText(JsonElement step, string type) =>
        type switch {
            "RUN_COMMAND" => Str(Obj(step, "runCommand", "combinedOutput"), "full"),
            "VIEW_FILE"   => Str(Obj(step, "viewFile"), "content"),
            "CODE_ACTION" => FirstText(Obj(step, "codeAction")),
            "MCP_TOOL"    => FirstText(Obj(step, "mcpTool")),
            _             => FirstText(Obj(step, "generic")),
        };

    static string? FirstText(JsonElement? payload) {
        if (payload is not { } p) return null;

        foreach (var key in (string[])["resultString", "output", "content", "result"])
            if (Str(p, key) is { Length: > 0 } text) return text;

        return null;
    }

    // The engine opens a result with "Created At:" / "Completed At:" lines, which agy's output drops too.
    static string WithoutTimestampHeader(string output) {
        var rest = output.AsSpan();
        while (rest.StartsWith("Created At:") || rest.StartsWith("Completed At:")) {
            var newline = rest.IndexOf('\n');
            rest = newline < 0 ? [] : rest[(newline + 1)..];
        }

        return rest.Length == output.Length ? output : rest.ToString();
    }

    void ApplyUsage(JsonElement generatorsUpdate, List<AcpEventEnvelope> envelopes) {
        if (!generatorsUpdate.TryGetProperty("generatorMetadatas", out var generators)) return;

        foreach (var generator in generators.EnumerateArray()) {
            if (Obj(generator, "chatModel") is not { } chat || Obj(chat, "usage") is not { } usage) continue;
            if (Str(usage, "responseId") is not { Length: > 0 } responseId || !_usageSeen.Add(responseId)) continue;

            var input  = Count(usage, "inputTokens");
            var cached = Count(usage, "cacheReadTokens");
            var gross  = input + cached;

            envelopes.Add(new AcpEventEnvelope(
                Kind: AcpEventKind.Usage,
                Model: model,
                ContextUsedTokens: gross,
                ContextWindowTokens: Obj(chat, "chatStartMetadata", "contextWindowMetadata") is { } window ? Count(window, "maxContextTokens") : null));

            envelopes.Add(new AcpEventEnvelope(
                Kind: AcpEventKind.TokenUsage,
                Model: model,
                UsageInputTokens: gross,
                UsageCachedInputTokens: cached > 0 ? cached : null,
                UsageOutputTokens: Count(usage, "outputTokens"),
                UsageReasoningTokens: Count(usage, "thinkingOutputTokens")));
        }
    }

    // The engine serializes 64-bit counters as strings.
    static long Count(JsonElement o, string key) =>
        o.TryGetProperty(key, out var v)
            ? v.ValueKind == JsonValueKind.Number ? v.GetInt64() : long.TryParse(v.GetString(), out var n) ? n : 0
            : 0;

    static string? Str(JsonElement? o, string key) =>
        o is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static JsonElement? Obj(JsonElement? o, params string[] path) {
        var current = o;
        foreach (var key in path) {
            if (current is not { ValueKind: JsonValueKind.Object } e || !e.TryGetProperty(key, out var next) || next.ValueKind != JsonValueKind.Object)
                return null;
            current = next;
        }

        return current;
    }
}
