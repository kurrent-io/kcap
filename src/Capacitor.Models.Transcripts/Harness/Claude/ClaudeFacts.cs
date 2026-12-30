using System.Text.Json;
using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Claude;

/// Claude Code's transcript as immutable facts. A response is charged once, by its `message.id`: its blocks are records
/// of their own that repeat its usage, with the results of its earlier calls written between them.
public sealed class ClaudeFacts : LineFactProjection<ClaudeFactContext> {
    public static readonly ClaudeFacts Instance = new();

    ClaudeFacts() { }

    public override FactContext CreateContext(string sessionId, string? agentId) => new ClaudeFactContext(sessionId);

    protected override ClaudeFactContext? Load(string sessionId, string? agentId, string saved) => ClaudeFactContext.Load(sessionId, saved);

    protected override ProjectionResult Project(JsonElement root, FactLine line, ClaudeFactContext context) {
        var recorded = ClaudeTranscriptEvents.Project(root, line.Text, line.Number, line.ReceivedAt, context.Recording);
        if (recorded.Events.Count == 0) return recorded;

        List<CanonicalEvent> events = [.. recorded.Events.Select(FactEvents.WithoutUsage)];
        foreach (var evt in events)
            if (evt.Payload is AssistantToolCallsGenerated calls) Describe(evt.EventId, calls, context);

        switch (root.Str("type")) {
            case "assistant":
                return recorded with { Events = Charge(root, events, context) };
            case "user" when events.Exists(e => e.Payload is ToolResultReceived):
                Settle(root, events, context);
                return recorded with { Events = events };
            // The person's next words end the response; a queued one lands in the middle of it.
            case "user":
                return recorded with { Events = [.. Close(context), .. events] };
            default:
                return recorded with { Events = events };
        }
    }

    protected override IReadOnlyList<CanonicalEvent> Finish(ClaudeFactContext context) => Close(context);

    static void Describe(Guid eventId, AssistantToolCallsGenerated calls, ClaudeFactContext context) {
        var copy = context.SeenCalls.Contains(eventId.ToString());
        foreach (var call in calls.ToolCalls) {
            ClaudeToolRequests.Of(call.ToolName, call.Arguments).ApplyTo(call);
            if (!copy) context.OpenCalls[call.CallId] = call.ToolName;
        }

        context.SeenCalls.Set(eventId.ToString(), true);
        ToolBudget.Fit(calls);
    }

    static void Settle(JsonElement root, List<CanonicalEvent> events, ClaudeFactContext context) {
        var results = root.Obj("message")!.Value.Arr("content")!.Value.EnumerateArray().Where(b => b.Str("type") == "tool_result").ToList();
        var report  = results.Count == 1 ? root.Prop("toolUseResult") : null;

        // The recording projection returns one event per result block, in their order.
        for (var i = 0; i < events.Count; i++) {
            var result = (ToolResultReceived)events[i].Payload;
            var tool   = context.ToolOf(events[i].EventId, result.CallId);

            var (outcome, details) = ClaudeToolOutcomes.Of(tool, result.Result, results[i].Bool("is_error") == true, report);
            FactEvents.Report(result, outcome, details);
            FactEvents.Drop(result, ClaudeCodeExtension.Slug, ClaudeCodeExtension.IsError);
        }
    }

    static List<CanonicalEvent> Charge(JsonElement root, List<CanonicalEvent> events, ClaudeFactContext context) {
        var message = root.Obj("message")!.Value;
        var usage   = ClaudeTranscriptEvents.UsageOf(message);

        // With no id to say which response it is part of, a record stands for one of its own: equal counts prove nothing.
        if (message.Str("id") is not { Length: > 0 } id)
            return [.. Close(context), .. events, .. usage is null ? [] : new[] { FactEvents.Usage(usage, [events[0].EventId], charged: 0, events[0].Timestamp, events[0].RecordTimestamp) }];

        if (context.ChargedResponses.Contains(id)) return events;

        IReadOnlyList<CanonicalEvent> closed = context.Response?.MessageId == id ? [] : Close(context);
        context.Response ??= new(id, [], null, events[0].Timestamp, events[0].RecordTimestamp);
        // A record written again is one event, and counts no more than it did.
        if (usage is not null && !context.Response.Targets.Contains(events[0].EventId))
            context.Response = context.Response with {
                Targets = [.. context.Response.Targets, events[0].EventId],
                Usage   = CanonicalEventJson.WriteUsage(usage),
            };

        // The turn's last response calls no tool, so nothing of it can come after its text.
        var ends = message.Str("stop_reason") == "end_turn" && events[^1].Payload is AssistantTextGenerated;
        return [.. closed, .. events, .. ends ? Close(context) : []];
    }

    static IReadOnlyList<CanonicalEvent> Close(ClaudeFactContext context) {
        if (context.Response is not { } response) return [];

        context.Response = null;
        context.Charged(response.MessageId);
        return response.Usage is { } usage
            ? [FactEvents.Usage(TokenUsage.Parser.ParseJson(usage), response.Targets, charged: 0, response.At, response.RecordTimestamp)]
            : [];
    }
}
