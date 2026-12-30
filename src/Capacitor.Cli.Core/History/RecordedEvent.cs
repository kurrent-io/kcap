using Capacitor.Cli.Core.Transcripts;

namespace Capacitor.Cli.Core.History;

/// <param name="Position">The event's place in the session's history, across all its sources.</param>
/// <param name="Source">The <see cref="HistorySource.Key"/> it was read from.</param>
/// <param name="Event">As committed, with its attachments.</param>
public sealed record RecordedEvent(int Position, string Source, CanonicalBatchEvent Event);
