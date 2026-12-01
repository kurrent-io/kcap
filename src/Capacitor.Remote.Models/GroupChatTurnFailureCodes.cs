namespace Capacitor.Remote.Models;

/// Reasons of a failed turn.
public static class GroupChatTurnFailureCodes {
    public const string LaunchFailed = "launch_failed";
    public const string NotDelivered = "not_delivered";
    public const string AgentStopped = "agent_stopped";
    public const string SessionMoved = "session_moved";
    public const string GroupClosed = "group_closed";
    public const string TurnFailed = "turn_failed";
    public const string MessageTooLargeForTransport = "message_too_large_for_transport";
    public const string SliceUnavailable = "slice_unavailable";
    public const string HostNotResumable = "host_not_resumable";
    public const string RecipientBecameMain = "recipient_became_main";
}
