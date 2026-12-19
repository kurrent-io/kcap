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
                    Describe(calls, payload, events, context);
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
        foreach (var callId in context.OpenCalls.Entries.Select(e => e.Key).ToList()) Complete(callId, events, context);
        return events;
    }

    static void Describe(AssistantToolCallsGenerated calls, JsonElement? payload, List<CanonicalEvent> events, CodexFactContext context) {
        var (ns, name) = (payload?.Str("namespace"), payload?.Str("name"));
        // A call is written into the turn that is current, which need not be the one that made it.
        var turn = payload?.Obj("internal_chat_message_metadata_passthrough")?.Str("turn_id") is { Length: > 0 } own ? own : context.Turn;

        foreach (var call in calls.ToolCalls) {
            CodexToolRequests.Of(name ?? call.ToolName, ns, call.Arguments).ApplyTo(call);

            var early = Retire(call, turn, events, context);
            // What ended a call nothing here had asked for is this one's only when both name the turn.
            context.Evidence.Remove(call.CallId, out var ended);
            context.OpenCalls.Set(call.CallId, new(call.ToolName, CodexCallScope.Of(name ?? call.ToolName, ns, turn), early, turn is not null && ended?.Turn == turn ? ended : null));
        }

        ToolBudget.Fit(calls);
    }

    /// An id used again is another call: what the last one left behind is not evidence for it, and a late record of that
    /// one's ending still has to find it. Returns an output that came before any call with the id and may be this one's.
    static CodexAnswered? Retire(ToolCallInfo call, string? turn, List<CanonicalEvent> events, CodexFactContext context) {
        var callId = call.CallId;
        var open   = context.OpenCalls[callId];
        Complete(callId, events, context);
        context.Results.Remove(callId, out var last);

        if (last?.CanAnswer(turn) == true) return last;

        if (last is { Call: null }) CodexExtension.Merge(call.Extensions, CodexExtension.InTurn(turn!));
        Archive(callId, last?.Scope ?? open?.Scope, last, context);
        return null;
    }

    static void Archive(string callId, CodexCallScope? scope, CodexAnswered? result, CodexFactContext context) {
        if (scope?.Turn is { } turn) context.Earlier.Set(CodexFactContext.EarlierKey(turn, callId), new(scope, result));
    }

    /// Settles a call that got no output after it from what was recorded beside it.
    static void Complete(string callId, List<CanonicalEvent> events, CodexFactContext context) {
        if (!context.OpenCalls.Remove(callId, out var call)) return;

        if (call!.Early is { } early) {
            context.Results.Set(callId, early with { Call = call.Scope, Header = null, Turn = null });
            if (early.Header is { } header && CodexOutputHeader.Amendment(call.Tool, header) is { } read) {
                // Made from the output's own record, which no other correction is made from.
                events.AddRange(Amend(callId, new(early.EventId, header.At, header.RecordTimestamp, read.ToString(), HasOutput: false), context));
            }
            if (call.Ended is { } ended) events.AddRange(Amend(callId, ended, context));
        } else if (call.Ended is { } evidence) {
            var result = evidence.Result(callId);
            context.Results.Set(callId, Answered(result, call.Scope));
            events.Add(result);
        }
    }

    static CodexAnswered Answered(CanonicalEvent result, CodexCallScope scope) => new(result.EventId, CodexEvidence.IsRefusal(((ToolResultReceived)result.Payload).Outcome), scope);

    static void Settle(ToolResultReceived result, CanonicalEvent evt, JsonElement? payload, CodexFactContext context) {
        context.OpenCalls.Remove(result.CallId, out var call);
        CodexHeader? header = null;

        if (payload is { } search && search.Str("type") == "web_search_call") {
            // Codex writes no output for a search; its status says it ran and nothing of what it found.
            result.Origin  = ToolTerms.Origin.Synthetic;
            result.Outcome = search.Str("status") switch {
                "completed" => ToolTerms.Outcome.Succeeded,
                "failed"    => ToolTerms.Outcome.Failed,
                _           => ToolTerms.Outcome.Unknown,
            };
        } else {
            var status = payload?.Str("status");
            // Only this record tells its tool without its call.
            var tool = call?.Tool ?? (payload?.Str("type") == "tool_search_output" ? "tool_search" : null);
            var (outcome, details) = CodexOutputHeader.Outcome(tool, result.Result, status);
            FactEvents.Report(result, outcome, details);
            if (tool is null) header = CodexOutputHeader.Read(result.Result, status, evt.Timestamp, evt.RecordTimestamp);
        }

        context.Evidence.Remove(result.CallId, out var unasked);
        if ((call?.Ended ?? unasked) is { } ended) {
            ended.Complete(result);
            header = header?.Beside(ended.Read());
        }
        // An output with no call open may be the next call's, so the one answered before it keeps its own.
        if (context.Results[result.CallId] is { } answered) Archive(result.CallId, answered.Scope, answered, context);
        context.Results.Set(result.CallId, new(evt.EventId, CodexEvidence.IsRefusal(result.Outcome), call?.Scope, header, unasked?.Turn));
    }

    static ProjectionResult Ended(JsonElement message, string itemType, CodexEvidence evidence, CodexFactContext context) {
        if (message.Str("call_id") is not { Length: > 0 } callId) return ProjectionResult.Empty;

        var turn = message.Str("turn_id");
        var (isLast, earlier) = Find(callId, itemType, turn, context);
        return isLast ? ProjectionResult.Of(Evidence(callId, turn, evidence, context))
             : earlier is not null ? ProjectionResult.Of(Late(callId, earlier, evidence, context))
             : ProjectionResult.Empty;
    }

    /// Which call with its id a record of an ending is about. The last one takes it when nothing is known against that,
    /// after an earlier one known to be of the record's own turn.
    static (bool IsLast, CodexEarlierCall? Earlier) Find(string callId, string itemType, string? turn, CodexFactContext context) {
        var last    = context.OpenCalls[callId]?.Scope ?? context.Results[callId]?.Scope;
        var covered = last?.Covers(itemType, turn) != false;
        if (covered && last?.IsOf(turn) == true) return (true, null);

        var earlier = turn is null ? null : context.Earlier[CodexFactContext.EarlierKey(turn, callId)];
        return earlier?.Scope.Covers(itemType, turn) == true ? (false, earlier) : (covered, null);
    }

    static List<CanonicalEvent> Evidence(string callId, string? turn, CodexEvidence evidence, CodexFactContext context) {
        if (context.OpenCalls[callId] is { } call) context.OpenCalls.Set(callId, call with { Ended = call.Ended?.With(evidence) ?? evidence });
        else if (context.Results[callId] is { } answered) return Amend(callId, answered.Scope is null ? evidence.InTurn(turn) : evidence, context);
        else {
            var held = context.Evidence[callId];
            // Endings of two turns are of two calls, and the output still to come is the later one's.
            if (held?.Turn is { } other && turn is not null && other != turn) held = null;
            context.Evidence.Set(callId, (held?.With(evidence) ?? evidence).InTurn(turn ?? held?.Turn));
        }

        return [];
    }

    /// No output that comes now can be told to be this call's, so the record settles it at once.
    static List<CanonicalEvent> Late(string callId, CodexEarlierCall earlier, CodexEvidence evidence, CodexFactContext context) {
        var key = CodexFactContext.EarlierKey(earlier.Scope.Turn!, callId);
        if (earlier.Result is { } answered) {
            var (amended, after) = Amend(callId, evidence, answered);
            context.Earlier.Set(key, earlier with { Result = after });
            return amended;
        }

        var result = evidence.Result(callId);
        context.Earlier.Set(key, earlier with { Result = Answered(result, earlier.Scope) });
        return [result];
    }

    static List<CanonicalEvent> Amend(string callId, CodexEvidence evidence, CodexFactContext context) {
        var (amended, after) = Amend(callId, evidence, context.Results[callId]!);
        context.Results.Set(callId, after);
        return amended;
    }

    static (List<CanonicalEvent> Events, CodexAnswered After) Amend(string callId, CodexEvidence evidence, CodexAnswered answered) {
        var amendment = evidence.Read();
        if (answered.Refused || amendment.Outcome == ToolTerms.Outcome.Unknown) amendment.ClearOutcome();
        if (amendment is { HasOutcome: false, Details: null, Extensions.Count: 0 }) return ([], answered);

        return ([FactEvents.Amend(evidence.RecordId, callId, answered.EventId, evidence.At, evidence.RecordTimestamp, amendment)],
                answered with { Refused = answered.Refused || CodexEvidence.IsRefusal(amendment.Outcome), Header = answered.Header?.Beside(amendment), Turn = answered.Turn ?? evidence.Turn });
    }

    static ProjectionResult Item(CodexItem item, string? turn, CodexRecord record, CodexFactContext context) {
        if (!item.IsCall || item.Id.Length == 0) return ProjectionResult.Empty;

        var result = CodexItemFacts.Result(item);
        var (isLast, earlier) = Find(item.Id, item.CallType, turn, context);
        if (earlier is not null || isLast && (context.OpenCalls.Contains(item.Id) || context.Results.Contains(item.Id))) {
            if (result is null) return ProjectionResult.Empty;

            var evidence = CodexEvidence.Of(record, CodexEndFacts.Item(item, result), hasOutput: result.Result.Length > 0);
            return ProjectionResult.Of(earlier is null ? Evidence(item.Id, turn, evidence, context) : Late(item.Id, earlier, evidence, context));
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
