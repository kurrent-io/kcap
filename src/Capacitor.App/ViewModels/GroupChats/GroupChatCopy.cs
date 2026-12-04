using System.Text.RegularExpressions;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;

namespace Capacitor.App.ViewModels.GroupChats;

/// App-owned group chat copy; a refusal code never reaches the user as is.
public static partial class GroupChatCopy {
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
        GroupChatRefusalCodes.ParticipantUnknown or GroupChatRefusalCodes.ParticipantLeft => $"{agentLabel} has left this conversation.",
        GroupChatRefusalCodes.AgentNotLive =>
            "This session's agent isn't running, so another agent can't join it. Start it again, then try again.",
        GroupChatRefusalCodes.InvalidRequest => "kcap couldn't accept that request. Try again, and update kcap if it keeps happening.",
        GroupChatRefusalCodes.InvalidText    => "This message has control characters, such as terminal colour codes. Remove them, then send it again.",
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

    public const string EmptyMessage = "That message is empty. Write something, then send it.";

    /// Nothing a reader would see: only whitespace and format characters such as zero-width spaces, which the server refuses
    /// as an empty message.
    public static bool IsEmptyMessage(string text) {
        foreach (var rune in text.EnumerateRunes())
            if (!System.Text.Rune.IsWhiteSpace(rune) && System.Text.Rune.GetUnicodeCategory(rune) != System.Globalization.UnicodeCategory.Format)
                return false;

        return true;
    }

    /// Why an invite brought no guest in.
    public static string InviteRefusal(string? code, string agentLabel, string daemonName) => code switch {
        GroupChatRefusalCodes.DaemonOffline => InviteOffline(daemonName),
        GroupChatRefusalCodes.VendorNotAdvertised or GroupChatRefusalCodes.GroupClosed or GroupChatRefusalCodes.SharedWorkspaceUnsupported =>
            Refusal(code, agentLabel, daemonName),
        _ => $"Couldn't invite {agentLabel}. Try again.",
    };

    public static string InviteOffline(string daemonName) => $"{daemonName} is offline. Invite once it reconnects.";

    /// Why a guest is still in the conversation; null when it is already gone.
    public static string? LeaveRefusal(string? code, string agentLabel, string daemonName) => code switch {
        GroupChatRefusalCodes.ParticipantUnknown => null,
        GroupChatRefusalCodes.HostCannotLeave or GroupChatRefusalCodes.GroupClosed => Refusal(code, agentLabel, daemonName),
        GroupChatRefusalCodes.DaemonOffline => $"{daemonName} is offline. Try again once it reconnects.",
        _ => $"Couldn't remove {agentLabel}. Try again.",
    };

    public static string PostureUnenforced(string agentLabel) =>
        $"{agentLabel} can't be held read-only on this machine. Its answers follow instructions only.";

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
        Quotable(reason) is { } quoted ? $"{agentLabel} couldn't answer: {quoted}" : $"{agentLabel} couldn't answer";

    public static string AskNotResumable(string agentLabel) => $"{agentLabel}'s session couldn't be resumed to answer. Retry once it can.";

    public static string AskRecipientBecameMain(string agentLabel) =>
        $"{agentLabel} became the main agent, so this question wasn't asked. Send it as a message instead.";

    public static string Divider(string agentLabel) => $"{agentLabel} is now the main agent";

    public static string Joined(string agentLabel) => $"{agentLabel} joined";

    /// A joined guest's open introduction: its session has taken it once <paramref name="running"/>.
    public static string Introducing(string agentLabel, bool running) => running ? $"{agentLabel} is introducing itself" : $"{agentLabel} is starting";

    public static string Left(string agentLabel) => $"{agentLabel} left";

    public static string ContinuedTheWork(string newMain, string formerHost) => $"{newMain} continued the work · {formerHost} left";

    public static string MainNotRunningYet(string newMain, string host) =>
        $"{newMain} isn't running yet, so {host} stays in the conversation. Finish switching once {newMain} runs.";

    public static string MainFailedToStart(string newMain, string host) =>
        $"{newMain} failed to start, so {host} stays in the conversation.";

    public static string ContinueConfirm(string host, string newAgent) =>
        $"{host} leaves this conversation and its session ends. {newAgent} continues the work in this worktree.";

    // The hand-over's steps, shown above the composer while they run.
    public static string HandOverJoining(string newAgent) => $"Bringing in {newAgent}…";
    public static string HandOverMakingMain(string newAgent) => $"Making {newAgent} the main agent…";
    public static string HandOverSending(string newAgent) => $"Sending your message to {newAgent}…";
    public static string HandOverWaiting(string newAgent) => $"Waiting for {newAgent} to start…";
    public static string HandOverLeaving(string host) => $"{host} is leaving…";

    // A crew chip's status, short enough for the bar.
    public static string CrewWorking(TimeSpan elapsed) => $"working {Clock(elapsed)}";
    public static string CrewAnswering(TimeSpan elapsed) => $"answering {Clock(elapsed)}";
    public static string CrewQueued(int position) => $"queued #{position}";
    public const string CrewNeedsApproval = "needs your approval";
    public const string CrewNeedsAnswer   = "needs your answer";
    public const string CrewCouldntAnswer = "couldn't answer · Retry";
    public const string CrewCouldntFinish = "couldn't finish";
    public const string CrewCouldntJoin   = "couldn't join";
    public const string CrewStarting      = "starting";
    public const string CrewIntroducing   = "introducing";
    public const string CrewOffline       = "offline";
    public const string CrewIdle          = "idle";
    public const string CloseFailed       = "Couldn't close the conversation. Try again.";

    static string Clock(TimeSpan elapsed) {
        var at = elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
        return $"{(int)at.TotalMinutes}:{at.Seconds:00}";
    }

    public static string JoinFailed(string agentLabel) => $"{agentLabel} couldn't join";

    /// The daemon's reason, unless the server had none to give and sent the failure code in its place.
    public static string LaunchFailed(string agentLabel, string? reason) =>
        string.IsNullOrWhiteSpace(reason) || reason == GroupChatTurnFailureCodes.LaunchFailed
            ? $"{agentLabel} couldn't start" : $"{agentLabel} couldn't start: {reason}";

    public static string WaitingOnUser(string agentLabel, string blocker) => blocker == GroupChatTurnBlockers.Question
        ? $"{agentLabel} is waiting for your answer" : $"{agentLabel} is waiting for your approval";

    /// Keyed on <paramref name="code"/> when the server sent one: the turn's own failure quotes <paramref name="reason"/>, any
    /// other code reads as its copy, and a code this app doesn't know as the generic sentence. Without a code, a bare code in
    /// <paramref name="reason"/> reads as its copy and real text is quoted.
    public static string TurnFailed(string agentLabel, string? reason, string? code = null) => code switch {
        null => CodeCopy(agentLabel, reason) ?? Couldnt(agentLabel, reason),
        GroupChatTurnFailureCodes.TurnFailed => Couldnt(agentLabel, reason),
        _ => CodeCopy(agentLabel, code) ?? $"{agentLabel} couldn't finish",
    };

    static string Couldnt(string agentLabel, string? reason) =>
        Quotable(reason) is { } quoted ? $"{agentLabel} couldn't finish: {quoted}" : $"{agentLabel} couldn't finish";

    static string? CodeCopy(string agentLabel, string? code) => code switch {
        GroupChatTurnFailureCodes.NotDelivered => $"Your message didn't reach {agentLabel}",
        GroupChatTurnFailureCodes.AgentStopped => $"{agentLabel} stopped before answering",
        GroupChatTurnFailureCodes.SessionMoved => $"{agentLabel} moved to another session before answering",
        GroupChatTurnFailureCodes.GroupClosed => $"The conversation closed before {agentLabel} answered",
        GroupChatTurnFailureCodes.MessageTooLargeForTransport => $"Your message is too large to send to {agentLabel}. Shorten it and try again.",
        GroupChatTurnFailureCodes.SliceUnavailable => $"kcap couldn't prepare the conversation for {agentLabel}. Try again.",
        GroupChatTurnFailureCodes.HostNotResumable => NotResumable(agentLabel),
        GroupChatTurnFailureCodes.RecipientBecameMain => AskRecipientBecameMain(agentLabel),
        _ => null,
    };

    /// The reason to quote after a colon: null when blank or a bare snake_case code, which is never user-facing.
    static string? Quotable(string? reason) =>
        string.IsNullOrWhiteSpace(reason) || BareCode().IsMatch(reason) ? null : reason;

    [GeneratedRegex("^[a-z0-9]+(_[a-z0-9]+)+$")]
    private static partial Regex BareCode();

    /// Why a turn that has waited past 20 s has not been sent; null for a reason this app doesn't know. A queued turn names
    /// <paramref name="ahead"/>, the agent whose turn it waits behind, when that is known.
    public static string? WaitingBecause(string agentLabel, string? reason, string? ahead = null) => reason switch {
        GroupChatTurnWaitReasons.AgentBusy => $"{agentLabel} is still finishing its last turn",
        GroupChatTurnWaitReasons.QuestionOpen => $"Waiting for your answer to {agentLabel}'s question",
        GroupChatTurnWaitReasons.DaemonOffline => "Your daemon is offline",
        GroupChatTurnWaitReasons.Queued => ahead is null ? "Queued behind another turn" : $"Queued behind {ahead}'s current turn",
        _ => null,
    };

    public static string NotResumable(string agentLabel) =>
        $"{agentLabel} couldn't be resumed with the conversation's tools, so it kept its own session. Send again to use it as it is.";

    public static string LateAnswer(string agentLabel) => $"{agentLabel} answered a message sent before the switch";
}
