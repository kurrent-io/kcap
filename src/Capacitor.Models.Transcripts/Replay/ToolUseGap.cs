namespace Capacitor.Models.Transcripts.Replay;

/// Why a call and a result that may belong together are shown apart. Nothing about their text, tool or time can decide it.
public enum ToolUseGap {
    None,

    /// The record carries no call id.
    NoCallId,

    /// Two calls with the same id, and no turn that tells them apart, were open at once, so neither a result nor a progress
    /// report can be given to one.
    SharedCallId,

    /// A result that no call in its source is waiting for.
    NoCall,
}
