using Capacitor.App.ViewModels.GroupChats;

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
    [Arguments("invalid_request", "Couldn't continue with Codex. Try again.")]
    [Arguments("message_id_conflict", "Couldn't continue with Codex. Try again.")]
    [Arguments("slice_unavailable", "Couldn't continue with Codex. Try again.")]
    [Arguments("message_too_large_for_transport", "Couldn't continue with Codex. Try again.")]
    [Arguments("made_up", "Couldn't continue with Codex. Try again.")]
    [Arguments(null, "Couldn't continue with Codex. Try again.")]
    public async Task A_refusal_maps_to_its_sentence(string? code, string expected) =>
        await Assert.That(GroupChatCopy.Refusal(code, "Codex", "box")).IsEqualTo(expected);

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
}
