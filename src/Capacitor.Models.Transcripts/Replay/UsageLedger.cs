using Capacitor.Models.Transcripts.Harness.Antigravity;
using Capacitor.Models.Transcripts.Harness.Codex;
using Capacitor.Models.Transcripts.Harness.Copilot;
using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Replay;

/// Counts each charge a source recorded once, in any of the ways one can be recorded. Equal counts are never taken for the
/// same charge.
static class UsageLedger {
    public static IReadOnlyList<UsageCharge> Read(SourceLog log, ReplayReferences references) {
        var charges    = new List<UsageCharge>();
        var attributed = new HashSet<Guid>();

        foreach (var evt in log.Events) {
            if (evt.Payload is not Kurrent.Agent.Schema.Events.UsageApplied applied) continue;

            if (ToolFactCheck.Fault(applied, evt.EventId) is { } fault) {
                references.Reject(log.Source, evt, null, fault);
                continue;
            }

            foreach (var id in applied.Targets.Select(t => Guid.Parse(t.EventId))) {
                attributed.Add(id);
                if (references.Target(log, evt, id, "targets") is { } target && !IsAssistant(target)) references.Reject(log.Source, evt, id, "targets: not an assistant event");
            }

            charges.Add(new(log.Source, evt.EventId, applied.Usage) {
                Charged = Guid.Parse(applied.Targets.Single(t => !t.IsEcho).EventId),
                Echoes  = [.. applied.Targets.Where(t => t.IsEcho).Select(t => Guid.Parse(t.EventId))],
            });
        }

        // An attribution says whose the tokens are, so the same tokens on one of its events are not another charge.
        foreach (var evt in log.Events) {
            if (Recorded(evt) is { } usage && !usage.Targets.Append(evt.EventId).Any(attributed.Contains))
                charges.Add(new(log.Source, evt.EventId, usage.Tokens) { Charged = IsAssistant(evt) ? evt.EventId : usage.Targets.Cast<Guid?>().FirstOrDefault() });
        }

        return charges;
    }

    static bool IsAssistant(CanonicalEvent evt) =>
        evt.Payload is AssistantTextGenerated or AssistantThinkingGenerated or AssistantToolCallsGenerated;

    /// The older representations: on the event itself, or restated after it.
    static (TokenUsage Tokens, IReadOnlyList<Guid> Targets)? Recorded(CanonicalEvent evt) => evt.Payload switch {
        CodexUsageBackfilledEvent p => (Tokens(p.Model, p.InputTokens, p.OutputTokens, p.CacheReadTokens, p.CacheWriteTokens, p.ReasoningTokens), [.. p.Targets.Where(t => !t.IsEcho).Concat(p.Targets.Where(t => t.IsEcho)).Select(t => t.EventId).Select(Parse).OfType<Guid>()]),
        AntigravityUsageBackfill p  => (Tokens(p.Model, p.InputTokens, p.OutputTokens, p.CacheReadTokens, p.CacheWriteTokens, null), []),
        CopilotUsageBackfill p      => (Tokens(p.Model, p.InputTokens, p.OutputTokens, p.CacheReadTokens, p.CacheWriteTokens, p.ReasoningTokens), []),
        _ when evt is { Usage: { } usage, UsageIsEcho: false } => (Facts.FactEvents.WithCacheCreation(usage, evt.CacheCreationTokens), []),
        _ => null,
    };

    static Guid? Parse(string id) => Guid.TryParse(id, out var parsed) ? parsed : null;

    static TokenUsage Tokens(string? model, long input, long output, long cacheRead, long? cacheWrite, long? reasoning) {
        var usage = new TokenUsage { InputTokens = input, OutputTokens = output, TotalTokens = input + output + cacheRead + (cacheWrite ?? 0), CachedInputTokens = cacheRead };
        if (model is not null) usage.Model               = model;
        if (reasoning is { } tokens) usage.ReasoningTokens = tokens;
        return Facts.FactEvents.WithCacheCreation(usage, cacheWrite);
    }
}
