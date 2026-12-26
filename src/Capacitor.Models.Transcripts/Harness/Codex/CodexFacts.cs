using System.Text.Json;
using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Replay;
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
        var record = CodexRecord.Of(line.Text, root.Str("timestamp"), line.ReceivedAt);
        var payload = root.Obj("payload");
        if (!context.Reads(record.Id, payload?.Str("call_id") ?? payload?.Obj("item")?.Str("id"))) return ProjectionResult.Empty;

        if ((root.Str("type") == "turn_context" || payload?.Str("type") == "task_started") && payload?.Str("turn_id") is { } turn) context.Turn = turn;

        if (root.Str("type") == "event_msg" && payload is { } message) {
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
                    Describe(calls, evt, payload, events, context);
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
        foreach (var (callId, history) in context.Waiting.ToList()) {
            foreach (var call in history.Calls.Where(c => c.IsOpen)) Complete(callId, call, history, events);
            events.AddRange(Lone(callId, history.Endings));
            history.Endings.Clear();
            context.Keep(callId, history);
        }

        return events;
    }

    static void Describe(AssistantToolCallsGenerated calls, CanonicalEvent evt, JsonElement? payload, List<CanonicalEvent> events, CodexFactContext context) {
        var (ns, name) = (payload?.Str("namespace"), payload?.Str("name"));
        var turn = TurnOf(payload) ?? context.Turn;

        foreach (var call in calls.ToolCalls) {
            CodexToolRequests.Of(name ?? call.ToolName, ns, call.Arguments).ApplyTo(call);

            var history = context.History(call.CallId);
            // Nothing tells two calls of one turn apart, so what is known settles the one before while it is the only one.
            foreach (var open in history.OpenIn(turn)) Complete(call.CallId, open, history, events);
            var made = new CodexCall { EventId = evt.EventId, Tool = call.ToolName, ItemType = CodexItem.TypeFor(name ?? call.ToolName, ns), Turn = turn };
            events.AddRange(Lone(call.CallId, history.Request(made)));
            PairEvidence.Name(call.Extensions, PairEvidence.Result, made.Early?.EventId.ToString());
            context.Keep(call.CallId, history);
        }

        ToolBudget.Fit(calls);
    }

    /// The turn a call's or an output's own record names. It is written into the turn that is current, which need not be
    /// the one that made the call.
    static string? TurnOf(JsonElement? payload) => payload?.Obj("internal_chat_message_metadata_passthrough")?.Str("turn_id") is { Length: > 0 } turn ? turn : null;

    /// Settles a call that got no output after it from what was recorded beside it.
    static void Complete(string callId, CodexCall call, CodexCallHistory history, List<CanonicalEvent> events) {
        var ended = call.Ended;
        if (call.Early is { } early) {
            call.Answer(early with { Header = null });
            if (early.Header is { } header && CodexOutputHeader.Amendment(call.Tool!, header) is { } read) {
                // Made from the output's own record, which no other correction is made from.
                events.AddRange(Amend(callId, call, read, new(early.EventId, header.At, header.RecordTimestamp)));
            }
            if (ended is not null) events.AddRange(End(callId, call, ended));
        } else if (ended is not null) {
            var result = ended.Result(callId, history.NameOf(call));
            call.Answer(Answered(result));
            events.Add(result);
        }
    }

    /// How something ended that nothing else tells of, or nothing says of what.
    static List<CanonicalEvent> Lone(string callId, IEnumerable<CodexEvidence> endings) => [.. endings.Select(e => e.Result(callId, ""))];

    static CodexAnswered Answered(CanonicalEvent evt, CodexHeader? header = null) {
        var result = (ToolResultReceived)evt.Payload;
        return new(evt.EventId, CodexVerdict.Of(result.Outcome, result.Details), header);
    }

    static void Settle(ToolResultReceived result, CanonicalEvent evt, JsonElement? payload, CodexFactContext context) {
        var history = context.History(result.CallId);
        var call    = result.CallId.Length > 0 ? history.Output(TurnOf(payload), context.Turn) : null;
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

        if (call is null) {
            // Several calls wait for it. A reader that has only one of them would give it to that one.
            if (result.CallId.Length > 0) PairEvidence.Name(result.Extensions, PairEvidence.Call, "");
            return;
        }

        call.Ended?.Complete(result);
        PairEvidence.Name(result.Extensions, PairEvidence.Call, history.NameOf(call));
        call.Answer(Answered(evt, header));
        context.Keep(result.CallId, history);
    }

    static ProjectionResult Ended(JsonElement message, CodexEvidence evidence, CodexFactContext context) {
        if (message.Str("call_id") is not { Length: > 0 } callId) return ProjectionResult.Empty;

        var history = context.History(callId);
        var call    = history.Find(evidence.ItemType, evidence.Turn, context.Turn);
        var events  = call is not null ? End(callId, call, evidence) : history.Hold(evidence, context.Turn) ? [] : Lone(callId, [evidence]);
        history.Remember(evidence);
        context.Keep(callId, history);
        return ProjectionResult.Of(events);
    }

    /// Adds a record of how the call ended, to the result it has or to the one it will have.
    static List<CanonicalEvent> End(string callId, CodexCall call, CodexEvidence evidence) {
        if (call.Result is null) {
            call.Ended = call.Ended?.With(evidence) ?? evidence;
            return [];
        }

        if (!call.IsAsked) call.ItemType = CodexEvidence.KindOf(call.ItemType, evidence.ItemType);
        return Amend(callId, call, evidence.Read(), evidence.Record);
    }

    static List<CanonicalEvent> Amend(string callId, CodexCall call, ToolResultAmended amendment, CodexRecord record) {
        var answered = call.Result!;
        var verdict  = answered.Verdict.With(CodexVerdict.Of(amendment.Outcome, amendment.Details));
        if (verdict.Outcome == answered.Verdict.Outcome) amendment.ClearOutcome();
        if (verdict.ExitCode == answered.Verdict.ExitCode) amendment.Details?.ClearExitCode();
        if (amendment.Details?.CalculateSize() == 0) amendment.Details = null;
        if (amendment is { HasOutcome: false, Details: null, Extensions.Count: 0 }) return [];

        call.Result = answered with { Verdict = verdict };
        return [FactEvents.Amend(record.Id, callId, answered.EventId, record.At, record.Timestamp, amendment)];
    }

    static ProjectionResult Item(CodexItem item, string? turn, CodexRecord record, CodexFactContext context) {
        if (!item.IsCall || item.Id.Length == 0) return ProjectionResult.Empty;

        // An item can be a call of its own, and a call is of the current turn unless it names another.
        turn ??= context.Turn;
        var history = context.History(item.Id);
        var result  = CodexItemFacts.Result(item);
        if (history.Find(item.CallType, turn, context.Turn) is { } known) {
            if (result is null) return ProjectionResult.Empty;

            var evidence = CodexEvidence.Of(record, CodexEndFacts.Item(item, result), hasOutput: result.Result.Length > 0, item.CallType, turn);
            var events   = End(item.Id, known, evidence);
            history.Remember(evidence);
            context.Keep(item.Id, history);
            return ProjectionResult.Of(events);
        }

        var info = CodexItemFacts.Call(item);
        var made = new CodexCall { EventId = record.Id, Tool = info.ToolName, ItemType = item.CallType, Turn = turn };
        var lone = history.Enter(made);

        var call = new AssistantToolCallsGenerated { Timestamp = Timestamp.FromDateTimeOffset(record.At) };
        call.ToolCalls.Add(info);
        ToolBudget.Fit(call);

        List<CanonicalEvent> recorded = [.. Lone(item.Id, lone), new(CanonicalEventTypes.AssistantToolCallsGenerated, call, record.Id, record.At, record.Timestamp)];
        if (result is not null) {
            // The ending's own record outranks the item, as it does when it comes after the item.
            made.Ended?.Complete(result);
            PairEvidence.Name(result.Extensions, PairEvidence.Call, history.NameOf(made));
            var ended = FactEvents.Result(result, TranscriptIds.CodexCompletion(record.Id), record.At.AddTicks(1), record.Timestamp);
            made.Answer(Answered(ended));
            recorded.Add(ended);
        }

        context.Keep(item.Id, history);
        return ProjectionResult.Of(recorded);
    }

    /// Null for a response that reported no counts.
    static CanonicalEvent? Charge(UsageApplied usage, CanonicalEvent evt) {
        if (usage.Usage.CalculateSize() == 0) return null;

        var charged = usage.Targets.ToList().FindIndex(t => !t.IsEcho);
        return FactEvents.Usage(FactEvents.WithCacheCreation(usage.Usage, usage.CacheCreationTokens), [.. usage.Targets.Select(t => t.EventId)], charged, evt.Timestamp, evt.RecordTimestamp);
    }
}
