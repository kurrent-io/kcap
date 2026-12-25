namespace Capacitor.Models.Transcripts.Harness.Claude;

/// A response whose records are still arriving: the first event of each that reported its usage, and the usage the last
/// of them reported, as the schema's JSON.
public sealed record ClaudeOpenResponse(string MessageId, IReadOnlyList<Guid> Targets, string? Usage, DateTimeOffset At, string? RecordTimestamp);
