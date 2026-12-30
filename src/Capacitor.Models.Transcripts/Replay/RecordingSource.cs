namespace Capacitor.Models.Transcripts.Replay;

/// The stream an event was recorded in: a session, or one of its agents. A call id means nothing outside it, because a
/// parent and its child can both have a `call_1`. Learning later who a child's parent is never changes it.
public sealed record RecordingSource(string SessionId, string? AgentId = null);
