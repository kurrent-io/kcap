using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Antigravity;

/// The Antigravity engine's updates as immutable facts, one JSON reply or stream frame per line. A step is projected
/// once, when it has ended, whatever it was sent as before. The trajectory the engine returns for a reopened conversation
/// is its history: every step in it is recorded already, and a call it cut off is not answered again. Prompts and tokens
/// are not read here; kcap sends the first and the conversation's database has the second.
public sealed class AntigravityEngineFacts : LineFactProjection<AntigravityEngineFactContext> {
    public static readonly AntigravityEngineFacts Instance = new();

    const string TypePrefix   = "CORTEX_STEP_TYPE_";
    const string StatusPrefix = "CORTEX_STEP_STATUS_";

    AntigravityEngineFacts() { }

    public override FactContext CreateContext(string sessionId, string? agentId) => new AntigravityEngineFactContext();

    protected override AntigravityEngineFactContext? Load(string sessionId, string? agentId, string saved) => AntigravityEngineFactContext.Load(saved);

    protected override ProjectionResult Project(JsonElement root, FactLine line, AntigravityEngineFactContext context) {
        if (root.Obj("trajectory") is { } history) {
            context.SettleBelow(Math.Max(Count(root, "numTotalSteps") ?? 0, history.Arr("steps")?.GetArrayLength() ?? 0));
            return ProjectionResult.Empty;
        }

        if (root.Str("trajectoryId") is not { } trajectory || root.Obj("mainTrajectoryUpdate")?.Obj("stepsUpdate") is not { } update) return ProjectionResult.Empty;
        if (update.Arr("indices") is not { } indices || update.Arr("steps") is not { } steps) return ProjectionResult.Empty;

        var events = new List<CanonicalEvent>();
        foreach (var (index, step) in indices.EnumerateArray().Zip(steps.EnumerateArray())) {
            if (!index.IsNumber || !index.TryGetInt64(out var place) || place < 0 || !step.IsObject || context.IsSettled(place)) continue;
            if (Word(step, "status", StatusPrefix) is not (AntigravityToolOutcomes.Done or AntigravityToolOutcomes.Error or AntigravityToolOutcomes.Canceled)) continue;

            context.Settle(place);
            Step(step, new(trajectory, place, step.Obj("metadata"), line.ReceivedAt), events);
        }

        return ProjectionResult.Of(events);
    }

    readonly record struct Place(string Trajectory, long Index, JsonElement? Metadata, DateTimeOffset ReceivedAt) {
        public CanonicalEvent Event(IMessage payload, string part, DateTimeOffset at, string? recordTimestamp) =>
            new(CanonicalEventTypes.Of(payload), payload, TranscriptIds.AntigravityEngineStep(Trajectory, Index, part), at, recordTimestamp);

        public (DateTimeOffset At, string? Record) Time(string key) {
            var written = Metadata?.Str(key);
            return DateTimeOffset.TryParse(written, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? (at, written) : (ReceivedAt, null);
        }
    }

    static void Step(JsonElement step, Place place, List<CanonicalEvent> events) {
        switch (Word(step, "type", TypePrefix)) {
            case "PLANNER_RESPONSE" when step.Obj("plannerResponse") is { } planner:
                Planner(planner, place, events);
                break;
            case "PLANNER_RESPONSE" or "USER_INPUT" or "ERROR_MESSAGE" or null:
                break;
            case { } type when place.Metadata?.Obj("toolCall")?.Str("id") is { } callId:
                Result(step, type, callId, place, events);
                break;
        }
    }

    static void Planner(JsonElement planner, Place place, List<CanonicalEvent> events) {
        var (at, record) = place.Time("createdAt");
        if (planner.Str("response") is { Length: > 0 } text)
            events.Add(place.Event(new AssistantTextGenerated { Content = text, Timestamp = Timestamp.FromDateTimeOffset(at) }, "text", at, record));

        if (planner.Arr("toolCalls") is not { } calls) return;

        var index = -1;
        foreach (var call in calls.EnumerateArray()) {
            index++;
            if (call.Str("name") is not { } name || call.Str("id") is not { } callId) continue;

            at = at.AddTicks(1);
            var generated = new AssistantToolCallsGenerated { Timestamp = Timestamp.FromDateTimeOffset(at) };
            generated.ToolCalls.Add(Call(name, callId, call.Str("argumentsJson"), out var translated));
            if (translated) generated.Extensions[AntigravityExtension.Slug] = AntigravityExtension.Native(name);
            ToolBudget.Fit(generated);
            events.Add(place.Event(generated, string.Create(CultureInfo.InvariantCulture, $"call:{index}"), at, record));
        }
    }

    static ToolCallInfo Call(string name, string callId, string? argumentsJson, out bool translated) {
        var (tool, arguments) = AntigravityToolNames.Translate(name, argumentsJson);
        translated = tool != name;

        var call = new ToolCallInfo { CallId = callId, ToolName = tool };
        if (Arguments(arguments) is { } given) call.Arguments = given;
        AntigravityToolRequests.Of(name, Arguments(argumentsJson), call.Arguments).ApplyTo(call);
        return call;
    }

    static Struct? Arguments(string? json) {
        if (json is null) return null;

        try {
            return JsonNode.Parse(json) is JsonObject parsed ? Struct.Parser.ParseJson(parsed.ToJsonString()) : TranscriptText.Wrap("arguments", json);
        } catch (JsonException) {
            return TranscriptText.Wrap("arguments", json);
        }
    }

    static void Result(JsonElement step, string type, string callId, Place place, List<CanonicalEvent> events) {
        var status  = Word(step, "status", StatusPrefix);
        var command = type == "RUN_COMMAND" ? step.Obj("runCommand") : null;
        var output  = AntigravityTranscriptEvents.WithoutTimingLines(Output(step, type)) ?? "";
        var exit    = command is { } ran ? Count(ran, "exitCode") : null;

        var (outcome, details) = AntigravityToolOutcomes.Of(status, failed: exit is not (null or 0), type == "RUN_COMMAND" ? output : null);
        if (exit is >= int.MinValue and <= int.MaxValue and var code) (details ??= new()).ExitCode = (int)code;
        if (status == AntigravityToolOutcomes.Done && type == "CODE_ACTION" && Applied(step) is { } change) (details ??= new()).AppliedChanges = new() { Items = { change } };

        var result = new ToolResultReceived { CallId = callId };
        if (output.Length > 0) result.Result = output;
        FactEvents.Report(result, outcome, details);

        var (at, record) = place.Time("completedAt");
        events.Add(FactEvents.Result(result, TranscriptIds.AntigravityEngineStep(place.Trajectory, place.Index, "result"), at, record));
    }

    /// The edit the step reports as made; what the step was asked to do is under another key.
    static ToolFileChange? Applied(JsonElement step) {
        if (step.Obj("codeAction")?.Obj("actionResult")?.Obj("edit") is not { } edit || edit.Str("absoluteUri") is not { } uri) return null;

        var path = uri.StartsWith("file://", StringComparison.Ordinal) && Uri.TryCreate(uri, UriKind.Absolute, out var address) ? address.LocalPath : uri;
        return ToolOperations.FileChange(edit.Bool("createFile") == true ? ToolTerms.Change.Create : ToolTerms.Change.Edit, path);
    }

    /// Only a command and a file view have a place of their own for their text; any other tool is searched for the usual
    /// keys.
    static string? Output(JsonElement step, string type) {
        var text = type switch {
            "RUN_COMMAND" => step.Obj("runCommand")?.Obj("combinedOutput")?.Str("full"),
            "VIEW_FILE"   => step.Obj("viewFile")?.Str("content"),
            _             => step.Obj(CamelCase(type)) is { } payload ? Text(payload, "resultString", "output", "content", "result") : null,
        };

        return text is { Length: > 0 } ? text : step.Obj("error") is { } error ? Text(error, "userErrorMessage", "shortError", "fullError") : null;
    }

    static string? Text(JsonElement payload, params ReadOnlySpan<string> keys) {
        foreach (var key in keys)
            if (payload.Str(key) is { Length: > 0 } text) return text;

        return null;
    }

    static string CamelCase(string type) {
        var words = type.ToLowerInvariant().Split('_', StringSplitOptions.RemoveEmptyEntries);
        return string.Concat(words.Select((w, i) => i == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..]));
    }

    static string? Word(JsonElement step, string key, string prefix) =>
        step.Str(key) is { } word ? word.StartsWith(prefix, StringComparison.Ordinal) ? word[prefix.Length..] : word : null;

    /// The engine writes a 64-bit count as a string.
    static long? Count(JsonElement element, string key) =>
        element.Num(key) ?? (long.TryParse(element.Str(key), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var count) ? count : null);
}
