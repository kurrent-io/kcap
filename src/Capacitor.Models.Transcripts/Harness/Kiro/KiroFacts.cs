using System.Text;
using System.Text.Json;
using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Kiro;

/// Kiro's session log as immutable facts.
public sealed class KiroFacts : LineFactProjection<KiroFactContext> {
    public static readonly KiroFacts Instance = new();

    KiroFacts() { }

    public override FactContext CreateContext(string sessionId, string? agentId) => new KiroFactContext(sessionId, Scope(sessionId, agentId));

    protected override KiroFactContext? Load(string sessionId, string? agentId, string saved) => KiroFactContext.Load(sessionId, Scope(sessionId, agentId), saved);

    static string Scope(string sessionId, string? agentId) => agentId is { Length: > 0 } ? $"{sessionId}:{agentId}" : sessionId;

    protected override ProjectionResult Project(JsonElement root, FactLine line, KiroFactContext context) {
        var recorded = KiroTranscriptEvents.Project(root, line.Text, context.Recording);
        if (recorded.Events.Count == 0) return recorded;

        var said = recorded.Events.Where(e => e.Payload is AssistantToolCallsGenerated or ToolResultReceived).ToLookup(Key, Said);
        // An event is not revised, and the id has no room for a second one.
        if (said.Any(s => s.Distinct().Skip(1).Any() || context.Seen.Contains(s.Key) && context.Seen[s.Key] != s.First()))
            return ProjectionResult.Reject("a tool call or result was written again with other content");

        var events = new List<CanonicalEvent>();
        foreach (var evt in recorded.Events) {
            switch (evt.Payload) {
                case AssistantToolCallsGenerated or ToolResultReceived when IsRepeat(evt, said, context):
                    continue;
                case AssistantToolCallsGenerated calls:
                    foreach (var call in calls.ToolCalls) KiroToolRequests.Of(call.ToolName, call.Arguments).ApplyTo(call);
                    ToolBudget.Fit(calls);
                    break;
                case ToolResultReceived result:
                    Settle(result);
                    break;
            }

            events.Add(FactEvents.WithoutUsage(evt));
        }

        // The recorder copies a turn's tokens onto the line of its last reply.
        if (recorded.Events[0] is { Usage: { } usage } first)
            events.Add(FactEvents.Usage(usage, [first.EventId], charged: 0, first.Timestamp, first.RecordTimestamp));

        return ProjectionResult.Of(events);
    }

    static bool IsRepeat(CanonicalEvent evt, ILookup<string, Guid> said, KiroFactContext context) {
        var key = Key(evt);
        if (context.Seen.Contains(key)) return true;

        context.Seen.Set(key, said[key].First());
        return false;
    }

    static string Key(CanonicalEvent evt) => evt.EventId.ToString("N");

    /// What a call or a result says, hashed, without its time, which differs on every writing of the same one.
    static Guid Said(CanonicalEvent evt) => TranscriptIds.Hash(Encoding.UTF8.GetBytes(evt.Payload switch {
        AssistantToolCallsGenerated calls => calls.ToolCalls[0].ToString(),
        ToolResultReceived result         => $"{result.Result}\n{result.Extensions}",
        _                                 => "",
    }));

    static void Settle(ToolResultReceived result) {
        var status = result.Extensions.TryGetValue(KiroExtension.Slug, out var block) ? block.Fields["status"].StringValue : null;
        FactEvents.Report(result, status switch {
            "success" => ToolTerms.Outcome.Succeeded,
            "error"   => ToolTerms.Outcome.Failed,
            _         => ToolTerms.Outcome.Unknown,
        });
        // A status with no typed word for it stays readable.
        if (status is null or "success" or "error") result.Extensions.Remove(KiroExtension.Slug);
    }
}
