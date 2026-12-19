using System.Text.Json;
using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// Codex's rollout as immutable facts. How a call ended is written apart from its output, on either side of it: a record
/// that comes first completes the result, one that comes after amends it. What a script ran is written only as completed
/// items with ids of their own, and nothing says which script ran one, so each is a call with no parent.
public sealed class CodexFacts : LineFactProjection<CodexFactContext> {
    public static readonly CodexFacts Instance = new();

    CodexFacts() { }

    public override FactContext CreateContext(string sessionId, string? agentId) => new CodexFactContext();

    protected override CodexFactContext? Load(string sessionId, string? agentId, string saved) => CodexFactContext.Load(saved);

    protected override ProjectionResult Project(JsonElement root, FactLine line, CodexFactContext context) {
        var payload = root.Obj("payload");
        if ((root.Str("type") == "turn_context" || payload?.Str("type") == "task_started") && payload?.Str("turn_id") is { } turn) context.Turn = turn;

        if (root.Str("type") == "event_msg" && payload is { } message) {
            var record = CodexRecord.Of(line.Text, root.Str("timestamp"), line.ReceivedAt);
            switch (message.Str("type")) {
                case "exec_command_end": return Ended(message, CodexItem.Command, CodexEvidence.Of(record, CodexEndFacts.Command(message), hasOutput: false), context);
                case "patch_apply_end":  return Ended(message, CodexItem.Files, CodexEvidence.Of(record, CodexEndFacts.Patch(message), hasOutput: false), context);
                case "item_completed":   return message.Obj("item") is { } item ? Item(new(item), message.Str("turn_id"), record, context) : ProjectionResult.Empty;
                // A turn's duration belongs to no call and no charge, and there is no fact that carries it.
                case "task_complete":    return ProjectionResult.Empty;
            }
        }

        var recorded = CodexRolloutEvents.Project(root, line.Text, line.ReceivedAt, context.Recording);
        context.Recording.EmittedResults.Clear();
        if (recorded.Events.Count == 0) return recorded;

        var events = new List<CanonicalEvent>();
        foreach (var evt in recorded.Events) {
            switch (evt.Payload) {
                case AssistantToolCallsGenerated calls:
                    Describe(calls, payload?.Str("namespace"), payload?.Str("name"), events, context);
                    events.Add(evt);
                    break;
                case ToolResultReceived result:
                    Settle(result, evt, payload, context);
                    events.Add(evt);
                    break;
                case UsageApplied usage:
                    if (Charge(usage, evt) is { } charge) events.Add(charge);
                    break;
                default:
                    events.Add(evt);
                    break;
            }
        }

        return recorded with { Events = events };
    }

    protected override IReadOnlyList<CanonicalEvent> Finish(CodexFactContext context) {
        var events = new List<CanonicalEvent>();
        foreach (var callId in context.Evidence.Entries.Select(e => e.Key).Where(context.OpenCalls.Contains).ToList()) Complete(callId, events, context);
        return events;
    }

    static void Describe(AssistantToolCallsGenerated calls, string? ns, string? name, List<CanonicalEvent> events, CodexFactContext context) {
        foreach (var call in calls.ToolCalls) {
            CodexToolRequests.Of(name ?? call.ToolName, ns, call.Arguments).ApplyTo(call);

            // An id used again is another call: what the first one left behind is not evidence for it.
            if (context.OpenCalls.Contains(call.CallId)) Complete(call.CallId, events, context);
            context.Evidence.Remove(call.CallId);
            context.Results.Remove(call.CallId, out var last);
            context.OpenCalls.Set(call.CallId, new(call.ToolName, CodexCallScope.Of(name ?? call.ToolName, ns, context.Turn), Early: last is { Call: null } ? last : null));
        }

        ToolBudget.Fit(calls);
    }

    /// Settles a call that got no output after it from what was recorded beside it.
    static void Complete(string callId, List<CanonicalEvent> events, CodexFactContext context) {
        if (!context.OpenCalls.Remove(callId, out var call) || !context.Evidence.Remove(callId, out var evidence)) return;

        if (call!.Early is { } early) {
            context.Results.Set(callId, early with { Call = call.Scope });
            events.AddRange(Amend(callId, evidence!, context));
            return;
        }

        var result = evidence!.Result(callId);
        context.Results.Set(callId, new(result.EventId, CodexEvidence.IsRefusal(((ToolResultReceived)result.Payload).Outcome), call.Scope));
        events.Add(result);
    }

    static void Settle(ToolResultReceived result, CanonicalEvent evt, JsonElement? payload, CodexFactContext context) {
        context.OpenCalls.Remove(result.CallId, out var call);

        if (payload is { } search && search.Str("type") == "web_search_call") {
            // Codex writes no output for a search; its status says it ran and nothing of what it found.
            result.Origin  = ToolTerms.Origin.Synthetic;
            result.Outcome = search.Str("status") switch {
                "completed" => ToolTerms.Outcome.Succeeded,
                "failed"    => ToolTerms.Outcome.Failed,
                _           => ToolTerms.Outcome.Unknown,
            };
        } else {
            var (outcome, details) = CodexOutputHeader.Outcome(call?.Tool, result.Result, payload?.Str("status"));
            FactEvents.Report(result, outcome, details);
        }

        if (context.Evidence.Remove(result.CallId, out var evidence)) evidence!.Complete(result);
        context.Results.Set(result.CallId, new(evt.EventId, CodexEvidence.IsRefusal(result.Outcome), call?.Scope));
    }

    /// The call an id stands for so far; null when none was seen.
    static CodexCallScope? Known(string callId, CodexFactContext context) => context.OpenCalls[callId]?.Scope ?? context.Results[callId]?.Call;

    static ProjectionResult Ended(JsonElement message, string itemType, CodexEvidence evidence, CodexFactContext context) =>
        message.Str("call_id") is { Length: > 0 } callId && Known(callId, context)?.Covers(itemType, message.Str("turn_id")) != false
            ? ProjectionResult.Of(Evidence(callId, evidence, context))
            : ProjectionResult.Empty;

    static List<CanonicalEvent> Evidence(string callId, CodexEvidence evidence, CodexFactContext context) {
        if (context.Results.Contains(callId)) return Amend(callId, evidence, context);

        var events = new List<CanonicalEvent>();
        if (context.Evidence.PushedOutBy(callId) is { } oldest) Complete(oldest, events, context);
        context.Evidence.Set(callId, context.Evidence[callId]?.With(evidence) ?? evidence);
        return events;
    }

    static List<CanonicalEvent> Amend(string callId, CodexEvidence evidence, CodexFactContext context) {
        var answered  = context.Results[callId]!;
        var amendment = evidence.Read();
        if (answered.Refused || amendment.Outcome == ToolTerms.Outcome.Unknown) amendment.ClearOutcome();
        if (amendment is { HasOutcome: false, Details: null, Extensions.Count: 0 }) return [];

        if (CodexEvidence.IsRefusal(amendment.Outcome)) context.Results.Set(callId, answered with { Refused = true });
        return [FactEvents.Amend(evidence.RecordId, callId, answered.EventId, evidence.At, evidence.RecordTimestamp, amendment)];
    }

    static ProjectionResult Item(CodexItem item, string? turn, CodexRecord record, CodexFactContext context) {
        if (!item.IsCall || item.Id.Length == 0) return ProjectionResult.Empty;

        var result  = CodexItemFacts.Result(item);
        var isKnown = context.OpenCalls.Contains(item.Id) || context.Results.Contains(item.Id);
        if (isKnown && Known(item.Id, context)?.Covers(item.CallType, turn) != false)
            return result is null
                ? ProjectionResult.Empty
                : ProjectionResult.Of(Evidence(item.Id, CodexEvidence.Of(record, CodexEndFacts.Item(item, result), hasOutput: result.Result.Length > 0), context));

        var call = new AssistantToolCallsGenerated { Timestamp = Timestamp.FromDateTimeOffset(record.At) };
        call.ToolCalls.Add(CodexItemFacts.Call(item));
        ToolBudget.Fit(call);

        var called = new CanonicalEvent(CanonicalEventTypes.AssistantToolCallsGenerated, call, record.Id, record.At, record.Timestamp);
        return ProjectionResult.Of(result is null
            ? [called]
            : [called, FactEvents.Result(result, TranscriptIds.CodexCompletion(record.Id), record.At.AddTicks(1), record.Timestamp)]);
    }

    /// Null for a response that reported no counts.
    static CanonicalEvent? Charge(UsageApplied usage, CanonicalEvent evt) {
        if (usage.Usage.CalculateSize() == 0) return null;

        var charged = usage.Targets.ToList().FindIndex(t => !t.IsEcho);
        return FactEvents.Usage(FactEvents.WithCacheCreation(usage.Usage, usage.CacheCreationTokens), [.. usage.Targets.Select(t => t.EventId)], charged, evt.Timestamp, evt.RecordTimestamp);
    }
}
