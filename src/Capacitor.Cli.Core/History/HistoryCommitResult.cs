namespace Capacitor.Cli.Core.History;

/// <param name="Checkpoint">The committed continuation, with <see cref="HistoryCommitOutcome.Committed"/> only.</param>
/// <param name="Line">The source line that was refused, for a conflict.</param>
/// <param name="Spent">The events whose dispatch another line already took.</param>
public sealed record HistoryCommitResult(
        HistoryCommitOutcome Outcome, SourceCheckpoint? Checkpoint = null, int? Line = null, IReadOnlyList<Guid>? Spent = null);
