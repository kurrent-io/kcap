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
                case "exec_command_end": return Ended(message, CodexEvidence.Of(record, CodexEndFacts.Command(message), hasOutput: false, CodexItem.Command, message.Str("turn_id")), context);
                case "patch_apply_end":  return Ended(message, CodexEvidence.Of(record, CodexEndFacts.Patch(message), hasOutput: false, CodexItem.Files, message.Str("turn_id")), context);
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
        var turn = TurnOf(payload) ?? context.Turn;

        foreach (var call in calls.ToolCalls) {
            CodexToolRequests.Of(name ?? call.ToolName, ns, call.Arguments).ApplyTo(call);

            var scope = CodexCallScope.Of(name ?? call.ToolName, ns, turn, NamesTurn(call.CallId, turn, context));
            CodexExtension.InTurn(call.Extensions, scope.NamedTurn);
            var early = Retire(call.CallId, turn, events, context);
            // What ended a call nothing here had asked for is this one's only when both name the turn and the kind agrees.
            context.Evidence.Remove(call.CallId, out var ended);
            context.OpenCalls.Set(call.CallId, new(scope, early, ended is not null && scope.IsOf(ended.Turn) && scope.Covers(ended.ItemType, ended.Turn) ? ended : null));
        }

        ToolBudget.Fit(calls);
    }

    /// The turn a call's or an output's own record names. It is written into the turn that is current, which need not be
    /// the one that made the call.
    static string? TurnOf(JsonElement? payload) => payload?.Obj("internal_chat_message_metadata_passthrough")?.Str("turn_id") is { Length: > 0 } turn ? turn : null;

    /// Whether a call made in <paramref name="turn"/> has to name it. Two calls with one id in one turn cannot be told apart
    /// by it, so the second does what the first did.
    static bool NamesTurn(string callId, string? turn, CodexFactContext context) {
        var last = context.OpenCalls[callId]?.Scope ?? context.Results[callId]?.Scope;
        if (last?.Turn == turn) return last?.NamesTurn == true;

        return context.Earlier[CodexFactContext.EarlierKey(turn, callId)]?.Scope.NamesTurn ?? last is not null;
    }

    /// An id used again is another call: what the last one left behind is not evidence for it, and a late record of that
    /// one's ending still has to find it. Returns an output that came in this turn before any call with the id, which may
    /// be this one's.
    static CodexAnswered? Retire(string callId, string? turn, List<CanonicalEvent> events, CodexFactContext context) {
        var open = context.OpenCalls[callId];
        Complete(callId, events, context);
        context.Results.Remove(callId, out var last);

        if (last is { Scope.IsAsked: false } && last.Scope.Turn == turn) return last;

        if ((last?.Scope ?? open?.Scope) is { } scope) Archive(callId, scope, last, context);
        return null;
    }

    static void Archive(string callId, CodexCallScope scope, CodexAnswered? result, CodexFactContext context) {
        var key = CodexFactContext.EarlierKey(scope.Turn, callId);
        // An output that nothing asked for does not hide a call of its turn from what is still written about that call.
        if (result is { Scope.IsAsked: false } && context.Earlier.Contains(key)) return;

        context.Earlier.Set(key, new(scope, result));
    }

    /// Settles a call that got no output after it from what was recorded beside it.
    static void Complete(string callId, List<CanonicalEvent> events, CodexFactContext context) {
        if (!context.OpenCalls.Remove(callId, out var call)) return;

        if (call!.Early is { } early) {
            context.Results.Set(callId, early with { Scope = call.Scope, Header = null });
            if (early.Header is { } header && CodexOutputHeader.Amendment(call.Scope.Tool!, header) is { } read) {
                // Made from the output's own record, which no other correction is made from.
                events.AddRange(Amend(callId, read, new(early.EventId, header.At, header.RecordTimestamp), context));
            }
            if (call.Ended is { } ended) events.AddRange(Amend(callId, ended, context));
        } else if (call.Ended is { } evidence) {
            var result = evidence.Result(callId, call.Scope);
            context.Results.Set(callId, Answered(result, call.Scope));
            events.Add(result);
        }
    }

    static CodexAnswered Answered(CanonicalEvent result, CodexCallScope scope) => new(result.EventId, CodexEvidence.IsRefusal(((ToolResultReceived)result.Payload).Outcome), scope);

    static void Settle(ToolResultReceived result, CanonicalEvent evt, JsonElement? payload, CodexFactContext context) {
        var callId = result.CallId;
        var named  = TurnOf(payload);
        var call   = context.OpenCalls[callId];
        // An output that names another turn is of a call before the open one.
        if (call?.Scope.MayBeOf(named) == false) call = null;

        context.Evidence.Remove(callId, out var unasked);
        if (named is not null && unasked?.Turn is { } other && other != named) unasked = null;

        var earlier = call is null && named is not null && context.Earlier[CodexFactContext.EarlierKey(named, callId)] is { Result: null } waiting ? waiting : null;
        var scope   = call?.Scope ?? earlier?.Scope ?? CodexCallScope.Unasked(named ?? unasked?.Turn ?? context.Turn);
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
            var tool = scope.Tool ?? (payload?.Str("type") == "tool_search_output" ? "tool_search" : null);
            var (outcome, details) = CodexOutputHeader.Outcome(tool, result.Result, status);
            FactEvents.Report(result, outcome, details);
            if (tool is null) header = CodexOutputHeader.Read(result.Result, status, evt.Timestamp, evt.RecordTimestamp);
        }

        if ((call?.Ended ?? unasked) is { } ended) {
            ended.Complete(result);
            header = header?.Beside(ended.Read());
        }
        CodexExtension.InTurn(result.Extensions, scope.NamedTurn);

        var answered = new CodexAnswered(evt.EventId, CodexEvidence.IsRefusal(result.Outcome), scope, header);
        if (call is not null) context.OpenCalls.Remove(callId);
        else if (earlier is not null || context.OpenCalls.Contains(callId)) {
            Archive(callId, scope, answered, context);
            return;
        }
        // An output with no call open may be the next call's, so the one answered before it keeps its own.
        else if (context.Results[callId] is { } last) Archive(callId, last.Scope, last, context);

        context.Results.Set(callId, answered);
    }

    static ProjectionResult Ended(JsonElement message, CodexEvidence evidence, CodexFactContext context) {
        if (message.Str("call_id") is not { Length: > 0 } callId) return ProjectionResult.Empty;

        var (isLast, earlier) = Find(callId, evidence.ItemType, evidence.Turn, context);
        return isLast ? ProjectionResult.Of(Evidence(callId, evidence, context))
             : earlier is not null ? ProjectionResult.Of(Late(callId, earlier, evidence, context))
             : ProjectionResult.Empty;
    }

    /// Which call with its id a record of an ending is about. One known to be of the record's own turn takes it, the last
    /// first; then the last, and then one of no known turn, when nothing is known against it.
    static (bool IsLast, CodexEarlierCall? Earlier) Find(string callId, string itemType, string? turn, CodexFactContext context) {
        var last    = context.OpenCalls[callId]?.Scope ?? context.Results[callId]?.Scope;
        var covered = last?.Covers(itemType, turn) != false;
        if (covered && last is { IsAsked: true } && last.IsOf(turn)) return (true, null);

        if (turn is not null && Earlier(turn) is { } ofTurn) return (false, ofTurn);

        return covered ? (true, null) : (false, Earlier(null));

        CodexEarlierCall? Earlier(string? key) =>
            context.Earlier[CodexFactContext.EarlierKey(key, callId)] is { } call && call.Scope.Covers(itemType, turn) ? call : null;
    }

    static List<CanonicalEvent> Evidence(string callId, CodexEvidence evidence, CodexFactContext context) {
        if (context.OpenCalls[callId] is { } call) context.OpenCalls.Set(callId, call with { Ended = call.Ended?.With(evidence) ?? evidence });
        else if (context.Results.Contains(callId)) return Amend(callId, evidence, context);
        else {
            var held = context.Evidence[callId];
            // Endings of two turns are of two calls, and the output still to come is the later one's.
            if (held?.Turn is { } other && evidence.Turn is { } turn && other != turn) held = null;
            context.Evidence.Set(callId, held?.With(evidence) ?? evidence);
        }

        return [];
    }

    /// Its id stands for another call now, so the record settles it without waiting for an output.
    static List<CanonicalEvent> Late(string callId, CodexEarlierCall earlier, CodexEvidence evidence, CodexFactContext context) {
        var key = CodexFactContext.EarlierKey(earlier.Scope.Turn, callId);
        if (earlier.Result is { } answered) {
            var (amended, after) = Amend(callId, evidence.Read(), evidence.Record, answered);
            context.Earlier.Set(key, earlier with { Result = after });
            return amended;
        }

        var result = evidence.Result(callId, earlier.Scope);
        context.Earlier.Set(key, earlier with { Result = Answered(result, earlier.Scope) });
        return [result];
    }

    static List<CanonicalEvent> Amend(string callId, CodexEvidence evidence, CodexFactContext context) => Amend(callId, evidence.Read(), evidence.Record, context);

    static List<CanonicalEvent> Amend(string callId, ToolResultAmended amendment, CodexRecord record, CodexFactContext context) {
        var (amended, after) = Amend(callId, amendment, record, context.Results[callId]!);
        context.Results.Set(callId, after);
        return amended;
    }

    static (List<CanonicalEvent> Events, CodexAnswered After) Amend(string callId, ToolResultAmended amendment, CodexRecord record, CodexAnswered answered) {
        if (answered.Refused || amendment.Outcome == ToolTerms.Outcome.Unknown) amendment.ClearOutcome();
        if (amendment is { HasOutcome: false, Details: null, Extensions.Count: 0 }) return ([], answered);

        // A corrected block replaces the result's whole, its turn included.
        if (amendment.Extensions.ContainsKey(CodexExtension.Slug)) CodexExtension.InTurn(amendment.Extensions, answered.Scope.NamedTurn);

        return ([FactEvents.Amend(record.Id, callId, answered.EventId, record.At, record.Timestamp, amendment)],
                answered with { Refused = answered.Refused || CodexEvidence.IsRefusal(amendment.Outcome), Header = answered.Header?.Beside(amendment) });
    }

    static ProjectionResult Item(CodexItem item, string? turn, CodexRecord record, CodexFactContext context) {
        if (!item.IsCall || item.Id.Length == 0) return ProjectionResult.Empty;

        var result = CodexItemFacts.Result(item);
        var (isLast, earlier) = Find(item.Id, item.CallType, turn, context);
        if (earlier is not null || isLast && (context.OpenCalls.Contains(item.Id) || context.Results.Contains(item.Id))) {
            if (result is null) return ProjectionResult.Empty;

            var evidence = CodexEvidence.Of(record, CodexEndFacts.Item(item, result), hasOutput: result.Result.Length > 0, item.CallType, turn);
            return ProjectionResult.Of(earlier is null ? Evidence(item.Id, evidence, context) : Late(item.Id, earlier, evidence, context));
        }

        var call = new AssistantToolCallsGenerated { Timestamp = Timestamp.FromDateTimeOffset(record.At) };
        call.ToolCalls.Add(CodexItemFacts.Call(item));
        if (NamesTurn(item.Id, turn, context)) {
            CodexExtension.InTurn(call.ToolCalls[0].Extensions, turn ?? "");
            if (result is not null) CodexExtension.InTurn(result.Extensions, turn ?? "");
        }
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
