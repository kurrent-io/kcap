using System.Globalization;
using System.Text.Json;
using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Antigravity;

/// Antigravity's transcript as immutable facts. A step written while it runs is progress, and its call stays open for the
/// step as it ends. Tokens are written per generation, by the conversation's database, and name no event to charge, so
/// they stay the events the recording projection makes of them.
public sealed class AntigravityFacts : LineFactProjection<AntigravityFactContext> {
    public static readonly AntigravityFacts Instance = new();

    AntigravityFacts() { }

    public override FactContext CreateContext(string sessionId, string? agentId) => new AntigravityFactContext(Scope(sessionId, agentId));

    protected override AntigravityFactContext? Load(string sessionId, string? agentId, string saved) => AntigravityFactContext.Load(Scope(sessionId, agentId), saved);

    static string Scope(string sessionId, string? agentId) => agentId is { Length: > 0 } ? $"{sessionId}:{agentId}" : sessionId;

    protected override ProjectionResult Project(JsonElement root, FactLine line, AntigravityFactContext context) {
        var recording = context.Recording;
        var status    = root.Str("status");
        var stepId    = TranscriptIds.AntigravityStep(line.Text);
        var place     = root.Num("step_index")?.ToString(CultureInfo.InvariantCulture);
        var isTool    = root.Str("type") is { } type && type is not ("USER_INPUT" or "PLANNER_RESPONSE" or "USAGE") && AntigravityTranscriptEvents.CanProject(type);

        if (isTool && place is not null) {
            if (context.RunningSteps[place] is { } running) recording.PairedCallIds[stepId] = running;
            // The step as it runs was waiting for its call; the step as it ends answers the same one.
            recording.Held.RemoveAll(h => h.Step == root.Num("step_index") && AntigravityToolOutcomes.IsOpen(context.HeldStatuses[Key(h.EventId)]));
        }

        var recorded = AntigravityTranscriptEvents.Project(root, line.Text, line.Number, line.ReceivedAt, recording);
        if (isTool && status is not null && recording.HeldResultIds.Contains(stepId)) context.HeldStatuses.Set(Key(stepId), status);

        var calls  = NativeCalls(root, stepId);
        var events = new List<CanonicalEvent>();
        foreach (var evt in recorded.Events) {
            switch (evt.Payload) {
                case AssistantToolCallsGenerated called:
                    foreach (var call in called.ToolCalls)
                        if (calls.TryGetValue(evt.EventId, out var native)) AntigravityToolRequests.Of(native.Name, native.Arguments, call.Arguments).ApplyTo(call);

                    ToolBudget.Fit(called);
                    events.Add(evt);
                    break;
                case ToolResultReceived result: {
                    var ended = evt.EventId == stepId ? status : context.HeldStatuses[Key(evt.EventId)];
                    var step  = evt.EventId == stepId ? place : null;
                    events.Add(AntigravityToolOutcomes.IsOpen(ended) ? Progress(result, evt, step, context) : Settle(result, evt, ended, step, context));
                    break;
                }
                case AntigravityUsageBackfill:
                    if (context.UsageRows.Contains(Key(evt.EventId))) break;

                    context.UsageRows.Set(Key(evt.EventId), true);
                    events.Add(evt);
                    break;
                default:
                    events.Add(evt);
                    break;
            }
        }

        context.Trim();
        return recorded with { Events = events };
    }

    static CanonicalEvent Progress(ToolResultReceived result, CanonicalEvent evt, string? place, AntigravityFactContext context) {
        if (place is not null) context.RunningSteps.Set(place, result.CallId);

        var progress = new ToolProgressReported { CallId = result.CallId, Timestamp = result.Timestamp };
        if (result.Result.Length > 0) progress.Content = result.Result;
        return evt with { EventType = CanonicalEventTypes.ToolProgressReported, Payload = progress };
    }

    static CanonicalEvent Settle(ToolResultReceived result, CanonicalEvent evt, string? status, string? place, AntigravityFactContext context) {
        if (place is not null) context.RunningSteps.Remove(place);

        var failed             = result.Extensions.ContainsKey(AntigravityExtension.Slug);
        var (outcome, details) = AntigravityToolOutcomes.Of(status, failed, result.Result);
        FactEvents.Report(result, outcome, details);
        FactEvents.Drop(result, AntigravityExtension.Slug, AntigravityExtension.IsError);
        return evt;
    }

    /// Each call of a planner step as Antigravity wrote it, by the id of the event it became.
    static Dictionary<Guid, (string Name, Struct? Arguments)> NativeCalls(JsonElement root, Guid stepId) {
        var calls = new Dictionary<Guid, (string, Struct?)>();
        if (root.Arr("tool_calls") is not { } written) return calls;

        var index = -1;
        foreach (var call in written.EnumerateArray()) {
            index++;
            if (call.Str("name") is { } name)
                calls[TranscriptIds.Sibling(stepId, string.Create(CultureInfo.InvariantCulture, $"toolcall:{index}"))] = (name, call.Obj("args") is { } args ? TranscriptText.StructOf(args) : null);
        }

        return calls;
    }

    static string Key(Guid eventId) => eventId.ToString("N");
}
