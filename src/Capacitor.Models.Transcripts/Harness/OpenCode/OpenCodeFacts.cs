using System.Text.Json;
using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.OpenCode;

/// OpenCode's messages as immutable facts. A line is a whole message, sent again when more of it has settled: what an
/// earlier line gave is left out, and the message is charged once, when it is complete.
public sealed class OpenCodeFacts : LineFactProjection<OpenCodeFactContext> {
    public static readonly OpenCodeFacts Instance = new();

    const string ErrorType = "error_type";

    OpenCodeFacts() { }

    public override FactContext CreateContext(string sessionId, string? agentId) => new OpenCodeFactContext();

    protected override OpenCodeFactContext? Load(string sessionId, string? agentId, string saved) => OpenCodeFactContext.Load(saved);

    protected override ProjectionResult Project(JsonElement root, FactLine line, OpenCodeFactContext context) {
        var recorded = OpenCodeTranscriptEvents.Project(root, line.ReceivedAt);
        if (recorded.Events.Count == 0) return recorded;

        var message = root.Obj("info") ?? root;
        var id      = message.Str("id") ?? recorded.Events[0].EventId.ToString();
        var sent    = context.Messages[id];
        var fresh   = recorded.Events.Where(e => sent?.Events.Contains(e.EventId) != true).Select(FactEvents.WithoutUsage).ToList();
        var states  = ToolStates(root, message);
        foreach (var evt in fresh) Describe(evt, root, states);

        // OpenCode runs one response at a time, so the next message ends the one before. A command the user runs does not.
        var events = sent is null && root.Str("type") != "shell" ? ChargeOpen(context) : [];
        events.AddRange(fresh);

        var first = recorded.Events[0];
        var state = new OpenCodeSentMessage(
            [.. sent?.Events ?? [], .. fresh.Select(e => e.EventId)], sent?.At ?? first.Timestamp, sent?.RecordTimestamp ?? first.RecordTimestamp,
            first.Usage is { } usage ? CanonicalEventJson.WriteUsage(FactEvents.WithCacheCreation(usage, first.CacheCreationTokens)) : sent?.Usage, sent?.Charged == true);

        var complete = message.Obj("time")?.Num("completed") is not null || message.Str("finish") is not null;
        if (complete && Charge(id, state) is { } charge) {
            events.Add(charge);
            state = state with { Charged = true, Usage = null };
        }

        context.Messages.Set(id, state.Charged ? state with { Usage = null } : state);
        return ProjectionResult.Of(events);
    }

    protected override IReadOnlyList<CanonicalEvent> Finish(OpenCodeFactContext context) => ChargeOpen(context);

    static List<CanonicalEvent> ChargeOpen(OpenCodeFactContext context) {
        var charges = new List<CanonicalEvent>();
        foreach (var (id, message) in context.Messages.Entries.ToList()) {
            if (Charge(id, message) is not { } charge) continue;

            charges.Add(charge);
            context.Messages.Set(id, message with { Charged = true, Usage = null });
        }

        return charges;
    }

    static CanonicalEvent? Charge(string messageId, OpenCodeSentMessage message) =>
        message is { Charged: false, Usage: { } usage }
            ? FactEvents.Usage(TokenUsage.Parser.ParseJson(usage), [message.Events[0]], charged: 0, message.At, message.RecordTimestamp, TranscriptIds.OpenCodeUsage(messageId))
            : null;

    static void Describe(CanonicalEvent evt, JsonElement root, Dictionary<Guid, JsonElement> states) {
        switch (evt.Payload) {
            case AssistantToolCallsGenerated calls:
                foreach (var call in calls.ToolCalls) {
                    var request = OpenCodeToolRequests.Of(call.ToolName, call.Arguments);
                    // A command outside any response is one the user ran.
                    (root.Str("type") == "shell" ? request with { Actor = ToolTerms.Actor.User } : request).ApplyTo(call);
                }

                ToolBudget.Fit(calls);
                break;
            case ToolResultReceived result when states.TryGetValue(evt.EventId, out var state): {
                var (outcome, details) = OpenCodeToolOutcomes.OfTool(state, result.Result);
                FactEvents.Report(result, outcome, details);
                Clean(result, state.Obj("error")?.Str("type"));
                break;
            }
            case ToolResultReceived result: {
                var (outcome, details) = OpenCodeToolOutcomes.OfShell(root);
                FactEvents.Report(result, outcome, details);
                Clean(result, errorType: null);
                break;
            }
        }
    }

    static void Clean(ToolResultReceived result, string? errorType) {
        var block = result.Extensions[OpenCodeExtension.Slug];
        if (errorType is not null) block.Fields[ErrorType] = Value.ForString(errorType);
        if (block.Fields.TryGetValue(OpenCodeExtension.Title, out var title) && string.IsNullOrEmpty(title.StringValue)) block.Fields.Remove(OpenCodeExtension.Title);
        FactEvents.Drop(result, OpenCodeExtension.Slug, OpenCodeExtension.Success, OpenCodeExtension.Status);
    }

    /// The state behind each tool result, by the id of the event the result became.
    static Dictionary<Guid, JsonElement> ToolStates(JsonElement root, JsonElement message) {
        var states = new Dictionary<Guid, JsonElement>();
        if ((root.Arr("parts") ?? root.Arr("content")) is not { } parts) return states;

        var isV1 = root.Obj("info") is not null;
        foreach (var part in parts.EnumerateArray()) {
            if (part.Str("type") != "tool" || part.Str("id") is not { } partId || part.Obj("state") is not { } state) continue;
            states[isV1 ? TranscriptIds.OpenCodeToolResult(partId) : TranscriptIds.OpenCodeCallResult(message.Str("id") ?? "", partId)] = state;
        }

        return states;
    }
}
