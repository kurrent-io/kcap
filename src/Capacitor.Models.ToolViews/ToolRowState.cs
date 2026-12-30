namespace Capacitor.Models.ToolViews;

/// How a row stands. Only <see cref="Succeeded"/> is a success.
public enum ToolRowState {
    Pending,
    Succeeded,
    Failed,
    Denied,
    Cancelled,

    /// Ended, and nothing recorded says how.
    Unknown,

    /// The session ended without a final result.
    Missing,

    /// The result is not among the loaded events.
    Unavailable,
}
