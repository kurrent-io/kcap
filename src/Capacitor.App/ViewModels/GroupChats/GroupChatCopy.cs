using Capacitor.Remote.Models;

namespace Capacitor.App.ViewModels.GroupChats;

/// App-owned group chat copy; a refusal code never reaches the user as is.
public static class GroupChatCopy {
    /// Empty for a refusal that means the change already happened: the caller re-reads and treats it as done.
    public static string Refusal(string? code, string agentLabel, string daemonName) => code switch {
        GroupChatRefusalCodes.SharedWorkspaceUnsupported =>
            $"{daemonName} can't share this session's worktree with another agent. Update kcap on {daemonName}, then try again.",
        GroupChatRefusalCodes.VendorNotAdvertised => $"{daemonName} doesn't offer {agentLabel}. Choose another agent.",
        GroupChatRefusalCodes.DaemonOffline       => $"{daemonName} is offline. Continue once it reconnects.",
        GroupChatRefusalCodes.AgentNotEligible =>
            "Another agent can't join this session: it's in a review flow, attached to a terminal, or shared.",
        GroupChatRefusalCodes.HostNotResumable =>
            "This session's agent has stopped and can't be resumed here, so another agent can't join it.",
        GroupChatRefusalCodes.HostNotOwned =>
            "This session works directly in your own checkout. Another agent can only join a session kcap started in its own worktree.",
        GroupChatRefusalCodes.GroupClosed        => "This conversation is closed.",
        GroupChatRefusalCodes.ParticipantUnknown => $"{agentLabel} has left this conversation.",
        GroupChatRefusalCodes.TurnNotCancellable => "That message has already finished.",
        GroupChatRefusalCodes.HostCannotLeave    => "The agent this conversation started with can't leave it.",
        GroupChatRefusalCodes.AlreadyGrouped or GroupChatRefusalCodes.AlreadyMain => "",
        _ => $"Couldn't continue with {agentLabel}. Try again.",
    };

    /// Why a hand-off to the host did not switch it to main; every sentence leaves the offer standing.
    public static string ContinueRefusal(string? code, string agentLabel, string daemonName) => code switch {
        GroupChatRefusalCodes.HostNotResumable => $"Couldn't continue with {agentLabel}: its session has stopped and can't be resumed.",
        GroupChatRefusalCodes.DaemonOffline    => $"{daemonName} is offline. Try again once it reconnects.",
        _ => $"Couldn't continue with {agentLabel}. Try again.",
    };

    public static string Divider(string agentLabel) => $"{agentLabel} is now the main agent";

    public static string Joined(string agentLabel) => $"{agentLabel} joined";

    public static string JoinFailed(string agentLabel) => $"{agentLabel} couldn't join";

    public static string TurnFailed(string agentLabel, string? reason) =>
        string.IsNullOrWhiteSpace(reason) ? $"{agentLabel} couldn't finish" : $"{agentLabel} couldn't finish: {reason}";

    public static string NotResumable(string agentLabel) =>
        $"{agentLabel} couldn't be resumed with the conversation's tools, so it kept its own session. Send again to use it as it is.";

    public static string LateAnswer(string agentLabel) => $"{agentLabel} answered a message sent before the switch";
}
