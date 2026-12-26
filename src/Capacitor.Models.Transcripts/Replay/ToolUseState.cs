namespace Capacitor.Models.Transcripts.Replay;

public enum ToolUseState {
    /// No final result yet, and one may still come.
    Pending,

    /// Has its final result, whatever the outcome.
    Answered,

    /// The session ended without a final result.
    Missing,

    /// No final result among the loaded events, and not all of them are loaded.
    Unavailable,
}
