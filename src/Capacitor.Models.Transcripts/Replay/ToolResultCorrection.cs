using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Replay;

/// The one rule for what a correction changes. Every reader of a corrected result goes through it, so a live view, a stored
/// history and a server's totals agree.
public static class ToolResultCorrection {
    /// The result as <paramref name="amendments"/> leave it, in their order, or the recorded one itself when there are none.
    /// The body and the call never change. Each field of the details replaces the known one whole, lists included, and so does
    /// each extension block.
    public static ToolResultReceived Apply(ToolResultReceived recorded, IReadOnlyList<ToolResultAmended> amendments) {
        if (amendments.Count == 0) return recorded;

        var result = recorded.Clone();
        foreach (var amendment in amendments) {
            if (amendment.HasOutcome) result.Outcome = amendment.Outcome;
            if (amendment.Details is { } evidence) result.Details = Merge(result.Details, evidence);
            foreach (var (slug, block) in amendment.Extensions) result.Extensions[slug] = block.Clone();
        }

        return result;
    }

    /// <paramref name="known"/> with what <paramref name="evidence"/> adds to it or replaces.
    internal static ToolResultDetails Merge(ToolResultDetails? known, ToolResultDetails evidence) {
        if (known is null) return evidence.Clone();

        if (evidence.HasExitCode) known.ExitCode               = evidence.ExitCode;
        if (evidence.HasDurationMs) known.DurationMs           = evidence.DurationMs;
        if (evidence.HasLines) known.Lines                     = evidence.Lines;
        if (evidence.HasMatches) known.Matches                 = evidence.Matches;
        if (evidence.HasOutputTruncated) known.OutputTruncated = evidence.OutputTruncated;
        if (evidence.HasPartial) known.Partial                 = evidence.Partial;
        if (evidence.AppliedChanges is { } changes) known.AppliedChanges = changes.Clone();
        if (evidence.Mcp is { } mcp) known.Mcp                           = mcp.Clone();
        if (evidence.McpResult is { } result) known.McpResult            = result.Clone();
        return known;
    }
}
