namespace Capacitor.Models.Transcripts.Replay;

/// What one event says about another that could not be applied. <paramref name="Reason"/> never quotes the payload.
public sealed record ReplayReference(RecordingSource Source, Guid EventId, string EventType, Guid? Target, string Reason);
