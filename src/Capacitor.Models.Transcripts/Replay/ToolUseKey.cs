namespace Capacitor.Models.Transcripts.Replay;

/// One occurrence of a call: the event that requested it and its place among that event's calls. A result with no call to
/// answer is keyed by its own event.
public sealed record ToolUseKey(RecordingSource Source, Guid EventId, int Slot);
