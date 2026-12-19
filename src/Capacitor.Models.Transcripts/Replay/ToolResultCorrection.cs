using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Replay;

/// The one rule for what a correction changes. Every reader of a corrected result goes through it, so a live view, a stored
/// history and a server's totals agree.
public static class ToolResultCorrection {
    /// The result as <paramref name="amendments"/> leave it, in their order, or the recorded one itself when there are none.
    /// The body and the call never change. Each field of the details replaces the known one whole, lists included, and so does
    /// each extension block. Details that the outcome or the body contradicts are left out.
    public static ToolResultReceived Apply(ToolResultReceived recorded, IReadOnlyList<ToolResultAmended> amendments) {
        var result = amendments.Aggregate(recorded, Correct);
        var shown  = ToolFactView.Of(result.Details, OutcomeOf(result), result.Result);
        if (ReferenceEquals(shown, result.Details)) return result;

        if (ReferenceEquals(result, recorded)) result = recorded.Clone();
        result.Details = shown;
        return result;
    }

    /// One correction that says what <paramref name="amendments"/> say in their order, for a reader that has the result and
    /// not them. It names no target.
    public static ToolResultAmended Combine(IReadOnlyList<ToolResultAmended> amendments) {
        var combined = new ToolResultAmended();
        foreach (var amendment in amendments) {
            if (amendment.HasOutcome) combined.Outcome = amendment.Outcome;
            if (amendment.Details is { } evidence) combined.Details = Merge(combined.Details, evidence);
            foreach (var (slug, block) in amendment.Extensions) combined.Extensions[slug] = block.Clone();
        }

        return combined;
    }

    /// A short reason when <paramref name="known"/> would contradict itself with the correction; null when it would not.
    public static string? Fault(ToolResultReceived known, ToolResultAmended amendment) {
        var result = Correct(known, amendment);
        return result.Details is { } details ? ToolFactCheck.Details(details, OutcomeOf(result), result.Result) : null;
    }

    static ToolResultReceived Correct(ToolResultReceived known, ToolResultAmended amendment) {
        var result = known.Clone();
        if (amendment.HasOutcome) result.Outcome = amendment.Outcome;
        if (amendment.Details is { } evidence) result.Details = Merge(result.Details, evidence);
        foreach (var (slug, block) in amendment.Extensions) result.Extensions[slug] = block.Clone();
        return result;
    }

    static string? OutcomeOf(ToolResultReceived result) => result is { HasOutcome: true, Outcome.Length: > 0 } ? result.Outcome : null;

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
