using Capacitor.Cli.Core.Transcripts;

namespace Capacitor.Cli.Sqlite.History;

/// <summary>What of a commit's events the store does not hold yet, and what keeps it from taking them as they are.</summary>
/// <param name="Spent">The events whose dispatch a line the store holds, or an earlier line of the same commit, already took.</param>
/// <param name="HeldAt">The last position of an event the commit repeats, or -1.</param>
/// <param name="Conflict">The line that repeats an event with other content.</param>
sealed record FreshRows(
        List<CanonicalBatchEvent> Events, List<CanonicalBatchAttachment> Attachments, List<(Guid Id, int Line)> Dispatches, List<Guid> Spent,
        int HeldAt, int? Conflict);
