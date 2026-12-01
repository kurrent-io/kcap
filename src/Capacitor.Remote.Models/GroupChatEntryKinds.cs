namespace Capacitor.Remote.Models;

/// Entry kinds of a group's log.
public static class GroupChatEntryKinds {
    public const string Message = "message";
    public const string MainChanged = "main_changed";
    public const string ParticipantJoined = "participant_joined";
    public const string ParticipantLeft = "participant_left";

    /// A failed turn's reason, carried in the entry's text; the turn is named by its id, not by a participant.
    public const string TurnFailed = "turn_failed";
}
