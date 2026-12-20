namespace Capacitor.Models.Transcripts.Replay;

/// What is known about the events before the first one loaded, which decides whether the only call with an id here is the
/// only one that had it.
public enum SourceStart {
    /// Everything the source recorded before is loaded.
    Whole,

    /// More was recorded before than was loaded.
    Cut,
}
