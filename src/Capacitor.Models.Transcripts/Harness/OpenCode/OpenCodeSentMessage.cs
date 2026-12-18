namespace Capacitor.Models.Transcripts.Harness.OpenCode;

/// A message as far as it has been projected: the events it gave, and its usage as the schema's JSON until it is charged.
public sealed record OpenCodeSentMessage(IReadOnlyList<Guid> Events, DateTimeOffset At, string? RecordTimestamp, string? Usage, bool Charged);
