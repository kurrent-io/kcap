using Capacitor.Cli.Core.Transcripts;

namespace Capacitor.Cli.Core.History;

/// <summary>One input range's outcome: the events it produced, where the source continues, and how to read on from there.
/// The store takes all of it or none.</summary>
/// <param name="From">The checkpoint the range was read from.</param>
/// <param name="State">The whole continuation after the range; the store keeps only what changed.</param>
/// <param name="Events">In source order; empty for input that only moved the continuation on.</param>
public sealed record HistoryCommit(
        SourceCheckpoint From, SourceCursor Cursor, int StateVersion, IReadOnlyDictionary<string, string> State,
        IReadOnlyList<CanonicalBatchEvent> Events);
