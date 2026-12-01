using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;

namespace Capacitor.App.ViewModels.GroupChats;

/// App-owned group chat copy; a refusal code never reaches the user as is.
public static class GroupChatCopy {
    /// Empty for a refusal that means the change already happened: the caller re-reads and treats it as done.
    /// <param name="recipientLabel">The guest a question went to.</param>
    public static string Refusal(string? code, string agentLabel, string daemonName, string? recipientLabel = null) => code switch {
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
        GroupChatRefusalCodes.RecipientIsMain    => $"{recipientLabel ?? AnotherAgent} is the main agent now. Remove @{recipientLabel ?? AnotherAgent} and send again.",
        GroupChatRefusalCodes.AsksUnavailable    => $"{recipientLabel ?? AnotherAgent} has left this conversation. Ask another agent.",
        GroupChatRefusalCodes.PointedMessageUnknown => "The message you asked about isn't in this conversation. Clear it and ask again.",
        GroupChatRefusalCodes.TurnNotRetryable   => "That turn has already moved on, so it can't be retried.",
        GroupChatRefusalCodes.AlreadyGrouped or GroupChatRefusalCodes.AlreadyMain => "",
        _ => $"Couldn't continue with {agentLabel}. Try again.",
    };

    /// Why a hand-off to the host did not switch it to main; every sentence leaves the offer standing.
    public static string ContinueRefusal(string? code, string agentLabel, string daemonName) => code switch {
        GroupChatRefusalCodes.HostNotResumable => $"Couldn't continue with {agentLabel}: its session has stopped and can't be resumed.",
        GroupChatRefusalCodes.DaemonOffline    => $"{daemonName} is offline. Try again once it reconnects.",
        _ => $"Couldn't continue with {agentLabel}. Try again.",
    };

    const string AnotherAgent = "That agent";

    /// Why a turn's Retry or Use latest output did nothing; the line stays so the user can try again.
    public static string TurnActionFailure(GroupChatCallKind kind, string? code, string daemonName) => kind switch {
        GroupChatCallKind.Refused => code switch {
            GroupChatRefusalCodes.TurnNotRetryable => Refusal(code, "", daemonName),
            GroupChatRefusalCodes.GroupClosed      => Refusal(code, "", daemonName),
            GroupChatRefusalCodes.DaemonOffline    => $"{daemonName} is offline. Try again once it reconnects.",
            _ => "That didn't work. Try again.",
        },
        GroupChatCallKind.Unauthorized => GroupChatInput.SignedOut,
        GroupChatCallKind.NotFound or GroupChatCallKind.Forbidden => "You can't change this conversation.",
        _ => "Couldn't reach kcap. Try again.",
    };

    public static string AskFailed(string agentLabel, string? reason) =>
        string.IsNullOrWhiteSpace(reason) ? $"{agentLabel} couldn't answer" : $"{agentLabel} couldn't answer: {reason}";

    public static string AskNotResumable(string agentLabel) => $"{agentLabel}'s session couldn't be resumed to answer. Retry once it can.";

    public static string Divider(string agentLabel) => $"{agentLabel} is now the main agent";

    public static string Joined(string agentLabel) => $"{agentLabel} joined";

    public static string JoinFailed(string agentLabel) => $"{agentLabel} couldn't join";

    public static string TurnFailed(string agentLabel, string? reason) =>
        string.IsNullOrWhiteSpace(reason) ? $"{agentLabel} couldn't finish" : $"{agentLabel} couldn't finish: {reason}";

    public static string NotResumable(string agentLabel) =>
        $"{agentLabel} couldn't be resumed with the conversation's tools, so it kept its own session. Send again to use it as it is.";

    public static string LateAnswer(string agentLabel) => $"{agentLabel} answered a message sent before the switch";
}
