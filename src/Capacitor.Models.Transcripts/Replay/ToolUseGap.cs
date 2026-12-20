namespace Capacitor.Models.Transcripts.Replay;

/// Why a call and a result that may belong together are shown apart. Nothing about their text, tool or time can decide it.
public enum ToolUseGap {
    None,

    /// The record carries no call id.
    NoCallId,

    /// A result or a progress report came while two calls with its id were open, and does not say which it is of.
    SharedCallId,

    /// A result that is known to be of no call in its source.
    NoCall,
}
