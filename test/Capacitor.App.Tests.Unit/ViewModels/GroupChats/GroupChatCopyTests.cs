using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Remote.Models;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

public class GroupChatCopyTests {
    [Test]
    [Arguments("shared_workspace_unsupported", "box can't share this session's worktree with another agent. Update kcap on box, then try again.")]
    [Arguments("vendor_not_advertised", "box doesn't offer Codex. Choose another agent.")]
    [Arguments("daemon_offline", "box is offline. Continue once it reconnects.")]
    [Arguments("agent_not_eligible", "Another agent can't join this session: it's in a review flow, attached to a terminal, or shared.")]
    [Arguments("host_not_resumable", "This session's agent has stopped and can't be resumed here, so another agent can't join it.")]
    [Arguments("host_not_owned", "This session works directly in your own checkout. Another agent can only join a session kcap started in its own worktree.")]
    [Arguments("group_closed", "This conversation is closed.")]
    [Arguments("participant_unknown", "Codex has left this conversation.")]
    [Arguments("turn_not_cancellable", "That message has already finished.")]
    [Arguments("host_cannot_leave", "The agent this conversation started with can't leave it.")]
    [Arguments("already_grouped", "")]
    [Arguments("already_main", "")]
    [Arguments("participant_left", "Codex has left this conversation.")]
    [Arguments("agent_not_live", "This session's agent isn't running, so another agent can't join it. Start it again, then try again.")]
    [Arguments("invalid_request", "kcap couldn't accept that request. Try again, and update kcap if it keeps happening.")]
    [Arguments("invalid_text", "This message has control characters, such as terminal colour codes. Remove them, then send it again.")]
    [Arguments("message_id_conflict", "Couldn't continue with Codex. Try again.")]
    [Arguments("slice_unavailable", "Couldn't continue with Codex. Try again.")]
    [Arguments("message_too_large_for_transport", "Couldn't continue with Codex. Try again.")]
    [Arguments("made_up", "Couldn't continue with Codex. Try again.")]
    [Arguments(null, "Couldn't continue with Codex. Try again.")]
    public async Task A_refusal_maps_to_its_sentence(string? code, string expected) =>
        await Assert.That(GroupChatCopy.Refusal(code, "Codex", "box")).IsEqualTo(expected);

    [Test]
    [Arguments("recipient_is_main", "Codex is the main agent now. Remove @Codex and send again.")]
    [Arguments("asks_unavailable", "Codex has left this conversation. Ask another agent.")]
    [Arguments("pointed_message_unknown", "The message you asked about isn't in this conversation. Clear it and ask again.")]
    [Arguments("turn_not_retryable", "That turn has already moved on, so it can't be retried.")]
    public async Task A_guest_refusal_maps_to_its_sentence(string code, string expected) =>
        await Assert.That(GroupChatCopy.Refusal(code, "Claude", "box", recipientLabel: "Codex")).IsEqualTo(expected);

    [Test]
    public async Task The_divider_names_the_new_main_agent() =>
        await Assert.That(GroupChatCopy.Divider("Codex")).IsEqualTo("Codex is now the main agent");

    [Test]
    public async Task A_late_answer_names_its_agent() =>
        await Assert.That(GroupChatCopy.LateAnswer("Claude")).IsEqualTo("Claude answered a message sent before the switch");

    [Test]
    public async Task A_failed_join_names_its_agent() =>
        await Assert.That(GroupChatCopy.JoinFailed("Codex")).IsEqualTo("Codex couldn't join");

    [Test]
    public async Task A_failed_turn_names_its_agent_and_reason() =>
        await Assert.That(GroupChatCopy.TurnFailed("Codex", "usage limit reached")).IsEqualTo("Codex couldn't finish: usage limit reached");

    [Test]
    public async Task A_failed_turn_without_a_reason_names_its_agent() =>
        await Assert.That(GroupChatCopy.TurnFailed("Codex", null)).IsEqualTo("Codex couldn't finish");

    [Test]
    [Arguments(GroupChatTurnFailureCodes.NotDelivered, "Your message didn't reach Codex")]
    [Arguments(GroupChatTurnFailureCodes.AgentStopped, "Codex stopped before answering")]
    [Arguments(GroupChatTurnFailureCodes.SessionMoved, "Codex moved to another session before answering")]
    [Arguments(GroupChatTurnFailureCodes.GroupClosed, "The conversation closed before Codex answered")]
    [Arguments(GroupChatTurnFailureCodes.MessageTooLargeForTransport, "Your message is too large to send to Codex. Shorten it and try again.")]
    [Arguments(GroupChatTurnFailureCodes.SliceUnavailable, "kcap couldn't prepare the conversation for Codex. Try again.")]
    [Arguments(GroupChatTurnFailureCodes.HostNotResumable, "Codex couldn't be resumed with the conversation's tools, so it kept its own session. Send again to use it as it is.")]
    [Arguments(GroupChatTurnFailureCodes.RecipientBecameMain, "Codex became the main agent, so this question wasn't asked. Send it as a message instead.")]
    [Arguments(GroupChatTurnFailureCodes.TurnFailed, "Codex couldn't finish")]
    [Arguments("some_future_code", "Codex couldn't finish")]
    public async Task A_failure_code_as_the_reason_reads_as_its_copy_never_the_code(string code, string expected) =>
        await Assert.That(GroupChatCopy.TurnFailed("Codex", code)).IsEqualTo(expected);

    [Test]
    [Arguments(GroupChatTurnWaitReasons.AgentBusy, "Codex is still finishing its last turn")]
    [Arguments(GroupChatTurnWaitReasons.QuestionOpen, "Waiting for your answer to Codex's question")]
    [Arguments(GroupChatTurnWaitReasons.DaemonOffline, "Your daemon is offline")]
    [Arguments(GroupChatTurnWaitReasons.Queued, "Queued behind another turn")]
    [Arguments("some_future_reason", null)]
    [Arguments(null, null)]
    public async Task A_waiting_turns_reason_reads_in_plain_words(string? reason, string? expected) =>
        await Assert.That(GroupChatCopy.WaitingBecause("Codex", reason)).IsEqualTo(expected);

    [Test]
    public async Task A_queued_turn_names_the_agent_whose_turn_it_waits_behind() =>
        await Assert.That(GroupChatCopy.WaitingBecause("Codex", GroupChatTurnWaitReasons.Queued, ahead: "Claude 2")).IsEqualTo("Queued behind Claude 2's current turn");
}
