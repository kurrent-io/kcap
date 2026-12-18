namespace Capacitor.Models.Transcripts.Harness.Codex;

/// A rollout line's id and time.
readonly record struct CodexRecord(Guid Id, DateTimeOffset At, string? Timestamp) {
    public static CodexRecord Of(string line, string? timestamp, DateTimeOffset receivedAt) {
        var (at, raw) = TranscriptTime.Resolve(timestamp, receivedAt);
        return new(TranscriptIds.CodexRecord(line), at, raw);
    }
}
