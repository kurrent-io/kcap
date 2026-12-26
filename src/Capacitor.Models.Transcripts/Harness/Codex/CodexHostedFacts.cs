using System.Text.Json;
using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Replay;
using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// The tool calls in the notifications of a Codex app server, one notification per line. A thread is a source of its own:
/// threads share the connection and can use the same item id at the same time, so the caller gives each its own context,
/// by <see cref="ThreadOf"/>. Text, reasoning and usage are not read here; the thread's rollout has them.
public sealed class CodexHostedFacts : LineFactProjection<CodexHostedFactContext> {
    public static readonly CodexHostedFacts Instance = new();

    CodexHostedFacts() { }

    /// The thread a notification is about, or null when it names none.
    public static string? ThreadOf(string notification) {
        try {
            using var document = JsonDocument.Parse(notification);
            return document.RootElement.Obj("params")?.Str("threadId");
        } catch (JsonException) {
            return null;
        }
    }

    public override FactContext CreateContext(string sessionId, string? agentId) => new CodexHostedFactContext();

    protected override CodexHostedFactContext? Load(string sessionId, string? agentId, string saved) => CodexHostedFactContext.Load(saved);

    protected override ProjectionResult Project(JsonElement root, FactLine line, CodexHostedFactContext context) {
        var method = root.Str("method");
        if (method is not ("item/started" or "item/completed") || root.Obj("params") is not { } notification || notification.Obj("item") is not { } json) return ProjectionResult.Empty;

        var item = new CodexItem(json);
        if (!item.IsCall || item.Id.Length == 0 || notification.Str("threadId") is not { } thread || notification.Str("turnId") is not { } turn) return ProjectionResult.Empty;

        var key   = CodexHostedFactContext.KeyOf(turn, item.Id);
        var seen  = context.Open.Contains(key);
        var ended = method == "item/completed";
        if (context.Ended.Contains(key) || (seen && !ended)) return ProjectionResult.Empty;

        if (ended) {
            context.Open.Remove(key);
            context.Ended.Set(key, true);
        } else {
            context.Open.Add(key);
        }

        var at     = Time(notification.Num(ended ? "completedAtMs" : "startedAtMs"), line.ReceivedAt);
        var callId = TranscriptIds.CodexItem(thread, turn, item.Id, "call");
        var events = new List<CanonicalEvent>();
        if (!seen) {
            var call = new AssistantToolCallsGenerated { Timestamp = Timestamp.FromDateTimeOffset(at) };
            call.ToolCalls.Add(CodexItemFacts.Call(item));
            ToolBudget.Fit(call);
            events.Add(new(CanonicalEventTypes.AssistantToolCallsGenerated, call, callId, at));
        }

        if (ended && CodexItemFacts.Result(item) is { } result) {
            // A reader pairs by the id alone, which says whose result this is only while one item has it.
            if (context.MayBeShared(item.Id)) PairEvidence.Name(result.Extensions, PairEvidence.Call, callId.ToString());
            events.Add(FactEvents.Result(result, TranscriptIds.CodexItem(thread, turn, item.Id, "result"), seen ? at : at.AddTicks(1), recordTimestamp: null));
        }

        return ProjectionResult.Of(events);
    }

    static DateTimeOffset Time(long? milliseconds, DateTimeOffset receivedAt) =>
        milliseconds is > 0 and < 253402300800000 and var reported ? DateTimeOffset.FromUnixTimeMilliseconds(reported) : receivedAt;
}
