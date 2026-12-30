namespace Capacitor.Models.Transcripts.Replay;

/// The last thing a call reported before its final result.
public sealed record ToolProgress(Guid EventId, DateTimeOffset At, string Content);
