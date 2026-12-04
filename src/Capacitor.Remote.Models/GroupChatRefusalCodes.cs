namespace Capacitor.Remote.Models;

/// Refusal codes a group chat write answers with.
public static class GroupChatRefusalCodes {
    public const string InvalidRequest = "invalid_request";
    /// <summary>The text holds a control character other than tab and newline, such as the ESC of a colour code.</summary>
    public const string InvalidText = "invalid_text";
    public const string AgentNotEligible = "agent_not_eligible";
    public const string AlreadyGrouped = "already_grouped";
    public const string HostNotResumable = "host_not_resumable";
    public const string HostNotOwned = "host_not_owned";
    public const string SharedWorkspaceUnsupported = "shared_workspace_unsupported";
    public const string VendorNotAdvertised = "vendor_not_advertised";
    public const string DaemonOffline = "daemon_offline";
    public const string GroupClosed = "group_closed";
    public const string ParticipantUnknown = "participant_unknown";
    public const string AlreadyMain = "already_main";
    public const string MessageIdConflict = "message_id_conflict";
    public const string TurnNotCancellable = "turn_not_cancellable";
    public const string HostCannotLeave = "host_cannot_leave";
    public const string RecipientIsMain = "recipient_is_main";
    public const string PointedMessageUnknown = "pointed_message_unknown";
    public const string TurnNotRetryable = "turn_not_retryable";
    public const string AsksUnavailable = "asks_unavailable";
    public const string ParticipantLeft = "participant_left";
    public const string AgentNotLive = "agent_not_live";
    /// The host cannot leave yet: the main's agent is not running.
    public const string MainNotReady = "main_not_ready";
}
