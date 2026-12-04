namespace Capacitor.Cli.Core.GroupChats;

public static class GroupChatReplyOutcomes {
    /// <summary>Received, not yet the answer: the server takes it as one only once the agent's own session shows the call.</summary>
    public const string Accepted       = "accepted";
    public const string Duplicate      = "duplicate";
    public const string TurnNotOpen    = "turn_not_open";
    public const string NotSentToAgent = "not_sent_to_agent";
    public const string TooLong        = "too_long";
    /// <summary>The reply has no visible text.</summary>
    public const string Empty          = "empty";
}
