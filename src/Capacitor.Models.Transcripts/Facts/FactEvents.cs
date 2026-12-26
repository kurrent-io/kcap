using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Facts;

/// Builds the facts that refer to other events, and cleans up the events the recording projections return.
static class FactEvents {
    /// One response's charge. The targets are the events whose records reported it: the one at <paramref name="charged"/>
    /// owns it and the others repeat it. Its id comes from the first of them, so replaying the response attributes the
    /// same charge again rather than another. A source that can report a response more than one way passes
    /// <paramref name="id"/>.
    public static CanonicalEvent Usage(TokenUsage usage, IReadOnlyList<Guid> targets, int charged, DateTimeOffset at, string? recordTimestamp, Guid? id = null) {
        var anchor  = targets[0];
        var applied = new Kurrent.Agent.Schema.Events.UsageApplied {
            AnchorEventId = anchor.ToString(),
            Usage         = usage,
            Timestamp     = Timestamp.FromDateTimeOffset(at),
        };
        for (var i = 0; i < targets.Count; i++)
            applied.Targets.Add(new UsageAttributionTarget { EventId = targets[i].ToString(), IsEcho = i != charged });

        return new(CanonicalEventTypes.UsageApplied, applied, id ?? TranscriptIds.UsageAttribution(anchor), at, recordTimestamp);
    }

    /// Later evidence for a result already returned, under an id made from the record that carries it.
    public static CanonicalEvent Amend(Guid recordId, string callId, Guid result, DateTimeOffset at, string? recordTimestamp, ToolResultAmended evidence) {
        evidence.TargetEventId = result.ToString();
        evidence.Timestamp     = Timestamp.FromDateTimeOffset(at);
        return new(CanonicalEventTypes.ToolResultAmended, evidence, TranscriptIds.ResultAmendment(recordId, callId), at, recordTimestamp);
    }

    public static CanonicalEvent Result(ToolResultReceived result, Guid id, DateTimeOffset at, string? recordTimestamp) {
        if (result.Details is { } details) Tools.ToolBudget.Fit(details);
        result.Timestamp = Timestamp.FromDateTimeOffset(at);
        return new(CanonicalEventTypes.ToolResultReceived, result, id, at, recordTimestamp);
    }

    /// The charge goes out as a fact of its own, so the event must not carry it as well.
    public static CanonicalEvent WithoutUsage(CanonicalEvent evt) =>
        evt.Usage is null && evt.CacheCreationTokens is null ? evt : evt with { Usage = null, CacheCreationTokens = null, UsageIsEcho = false };

    /// The schema's usage has no slot for cache writes, which ride in its free-form counts.
    public static TokenUsage WithCacheCreation(TokenUsage usage, long? tokens) {
        if (tokens is not (> 0 and var written)) return usage;

        var counted = usage.Clone();
        (counted.AdditionalCounts ??= new()).Fields["cache_creation_input_tokens"] = Value.ForNumber(written);
        return counted;
    }

    /// Drops a vendor's own spelling of a fact the typed fields now hold, and its block with it when nothing else is left.
    public static void Drop(ToolResultReceived result, string slug, params ReadOnlySpan<string> fields) {
        if (!result.Extensions.TryGetValue(slug, out var block)) return;

        foreach (var field in fields) block.Fields.Remove(field);
        if (block.Fields.Count == 0) result.Extensions.Remove(slug);
    }

    public static void Report(ToolResultReceived result, string outcome, ToolResultDetails? details = null) {
        result.Outcome = outcome;
        result.Origin  = Tools.ToolTerms.Origin.Reported;
        if (details is null || details.CalculateSize() == 0) return;

        Tools.ToolBudget.Fit(details);
        result.Details = details;
    }
}
