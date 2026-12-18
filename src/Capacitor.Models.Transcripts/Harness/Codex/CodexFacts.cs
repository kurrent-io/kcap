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
        if (root.Str("type") == "event_msg" && payload is { } message) {
            var record = CodexRecord.Of(line.Text, root.Str("timestamp"), line.ReceivedAt);
            switch (message.Str("type")) {
                case "exec_command_end": return Evidence(message.Str("call_id"), CodexEvidence.Of(record, CodexEndFacts.Command(message), hasOutput: false), context);
                case "patch_apply_end":  return Evidence(message.Str("call_id"), CodexEvidence.Of(record, CodexEndFacts.Patch(message), hasOutput: false), context);
                case "item_completed":   return message.Obj("item") is { } item ? Item(new(item), record, context) : ProjectionResult.Empty;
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
            context.Results.Remove(call.CallId);
            context.OpenCalls.Set(call.CallId, call.ToolName);
        }

        ToolBudget.Fit(calls);
    }

    /// Settles a call whose output never came from what was recorded beside it.
    static void Complete(string callId, List<CanonicalEvent> events, CodexFactContext context) {
        context.OpenCalls.Remove(callId);
        if (context.Evidence.Remove(callId, out var evidence)) events.Add(evidence!.Result(callId));
    }

    static void Settle(ToolResultReceived result, CanonicalEvent evt, JsonElement? payload, CodexFactContext context) {
        context.OpenCalls.Remove(result.CallId, out var tool);

        if (payload is { } search && search.Str("type") == "web_search_call") {
            // Codex writes no output for a search; its status says it ran and nothing of what it found.
            result.Origin  = ToolTerms.Origin.Synthetic;
            result.Outcome = search.Str("status") switch {
                "completed" => ToolTerms.Outcome.Succeeded,
                "failed"    => ToolTerms.Outcome.Failed,
                _           => ToolTerms.Outcome.Unknown,
            };
        } else {
            var (outcome, details) = CodexOutputHeader.Outcome(tool, result.Result, payload?.Str("status"));
            FactEvents.Report(result, outcome, details);
        }

        if (context.Evidence.Remove(result.CallId, out var evidence)) evidence!.Complete(result);
        context.Results.Set(result.CallId, new(evt.EventId, CodexEvidence.IsRefusal(result.Outcome)));
    }

    static ProjectionResult Evidence(string? callId, CodexEvidence evidence, CodexFactContext context) {
        if (callId is not { Length: > 0 }) return ProjectionResult.Empty;

        if (context.Results[callId] is not { } answered) {
            context.Evidence.Set(callId, evidence);
            return ProjectionResult.Empty;
        }

        var amendment = evidence.Read();
        if (answered.Refused || amendment.Outcome == ToolTerms.Outcome.Unknown) amendment.ClearOutcome();
        return amendment is { HasOutcome: false, Details: null, Extensions.Count: 0 }
            ? ProjectionResult.Empty
            : ProjectionResult.Of([FactEvents.Amend(evidence.RecordId, callId, answered.EventId, evidence.At, evidence.RecordTimestamp, amendment)]);
    }

    static ProjectionResult Item(CodexItem item, CodexRecord record, CodexFactContext context) {
        if (!item.IsCall || item.Id.Length == 0) return ProjectionResult.Empty;

        var result = CodexItemFacts.Result(item);
        if (context.OpenCalls.Contains(item.Id) || context.Results.Contains(item.Id)) {
            if (result is null) return ProjectionResult.Empty;

            return Evidence(item.Id, CodexEvidence.Of(record, CodexEndFacts.Item(item, result), hasOutput: result.Result.Length > 0), context);
        }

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
