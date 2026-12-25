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
        var isTool    = root.Str("type") is { } type and not ("USER_INPUT" or "PLANNER_RESPONSE" or "USAGE") && AntigravityTranscriptEvents.CanProject(type);

        if (isTool && place is not null) {
            if (context.RunningSteps.GetValueOrDefault(place) is { } running) recording.PairedCallIds[stepId] = running;
            // The step as it runs was waiting for its call; the step as it ends answers the same one.
            recording.Held.RemoveAll(h => h.Step == root.Num("step_index") && AntigravityToolOutcomes.IsOpen(context.HeldSteps.GetValueOrDefault(h.EventId)?.Status));
        }

        var recorded = AntigravityTranscriptEvents.Project(root, line.Text, line.Number, line.ReceivedAt, recording);
        var step     = new AntigravityToolStep(status, place, root.Str("error") is { Length: > 0 });
        if (isTool && recording.HeldResultIds.Contains(stepId)) context.HeldSteps[stepId] = step;

        var calls  = NativeCalls(root, stepId);
        var events = new List<CanonicalEvent>();
        foreach (var evt in recorded.Events) {
            switch (evt.Payload) {
                case AssistantToolCallsGenerated called:
                    foreach (var call in called.ToolCalls)
                        if (calls.TryGetValue(evt.EventId, out var native)) AntigravityToolRequests.Of(native.Name, native.Arguments, call.Arguments).ApplyTo(call);

                    ToolBudget.Fit(called);
                    foreach (var call in called.ToolCalls)
                        if (call.Invocation?.Via == ToolTerms.Via.Shell) context.Commands.Add(call.CallId);

                    events.Add(evt);
                    break;
                case ToolResultReceived result: {
                    var answers = evt.EventId == stepId ? step : context.HeldSteps.GetValueOrDefault(evt.EventId) ?? new(null, null, false);
                    events.Add(AntigravityToolOutcomes.IsOpen(answers.Status) ? Progress(result, evt, answers, context) : Settle(result, evt, answers, context));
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

    static CanonicalEvent Progress(ToolResultReceived result, CanonicalEvent evt, AntigravityToolStep step, AntigravityFactContext context) {
        if (step.Place is { } place) context.RunningSteps[place] = result.CallId;

        var progress = new ToolProgressReported { CallId = result.CallId, Timestamp = result.Timestamp };
        if (result.Result.Length > 0) progress.Content = result.Result;
        return evt with { EventType = CanonicalEventTypes.ToolProgressReported, Payload = progress };
    }

    static CanonicalEvent Settle(ToolResultReceived result, CanonicalEvent evt, AntigravityToolStep step, AntigravityFactContext context) {
        if (step.Place is { } place) context.RunningSteps.Remove(place);

        // The recording projection looks for a command's failure in the text of any tool.
        var isCommand          = context.Commands.Remove(result.CallId);
        var failed             = step.HasError || isCommand && result.Extensions.ContainsKey(AntigravityExtension.Slug);
        var (outcome, details) = AntigravityToolOutcomes.Of(step.Status, failed, isCommand ? result.Result : null);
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
