namespace Capacitor.Models.Transcripts.Replay;

/// What is known about the events after the last one loaded, which decides what an unanswered call means.
public enum SourceEnd {
    /// More may come.
    Open,

    /// The session is over and everything it recorded is loaded.
    Ended,

    /// More was recorded than was loaded.
    Cut,
}
