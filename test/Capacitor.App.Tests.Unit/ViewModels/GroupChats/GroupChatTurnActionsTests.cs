using System.Reactive.Linq;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;
using NSubstitute;
using static Capacitor.App.Tests.Unit.ViewModels.GroupChats.GroupChatRig;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

/// An unclear turn offers its latest output or a retry, a failed one a retry, whatever its kind; a question to a guest
/// reads as one, and a refused action says why on its own line.
public class GroupChatTurnActionsTests {
    static readonly Guid Sent = Guid.NewGuid();

    static string Label(string vendor) => vendor switch { "claude" => "Claude", "codex" => "Codex", _ => vendor };

    static Task Run(Func<GroupChatRig, GroupTurnsViewModel, Task> body) => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var rig = new GroupChatRig();
        rig.Pages.Enqueue(new() {
            Entries = [new() {
                Cursor = "1", Kind = GroupChatEntryKinds.Message, At = T0, MessageId = Sent, Text = "is this right?",
                Author = new() { Kind = "user", Id = "u1", Display = "Roman" },
            }],
        });
        using var vm = new GroupTurnsViewModel(rig.Session, rig.Client, Label, _ => { });
        await body(rig, vm);
    });

    static async Task ShowAsync(GroupChatRig rig, string main, params GroupChatTurnDto[] turns) {
        rig.Detail = DetailWith(main, GroupChatStates.Open, turns);
        await rig.ReadyAsync();
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(GroupChatTurnKinds.Main, GroupChatStates.Unclear, null, "Use latest output", "Retry")]
    [Arguments(GroupChatTurnKinds.Main, GroupChatStates.Failed, GroupChatTurnFailureCodes.AgentStopped, "Retry", "Continue with Claude")]
    [Arguments(GroupChatTurnKinds.Main, GroupChatStates.Running, null, "Stop", null)]
    [Arguments(GroupChatTurnKinds.Ask, GroupChatStates.Unclear, null, "Use latest output", "Retry")]
    [Arguments(GroupChatTurnKinds.Ask, GroupChatStates.Failed, GroupChatTurnFailureCodes.AgentStopped, "Retry", null)]
    [Arguments(GroupChatTurnKinds.Ask, GroupChatStates.Waiting, null, "Cancel", null)]
    [Arguments(GroupChatTurnKinds.Ask, GroupChatStates.Running, null, "Stop", null)]
    public Task Turn_actions_follow_the_state(string kind, string state, string? reason, string action, string? second) => Run(async (rig, vm) => {
        await ShowAsync(rig, "codex", Turn(state, kind: kind, reason: reason, messageId: Sent));

        var row = vm.Rows.Single();
        await Assert.That(row.ActionLabel).IsEqualTo(action);
        await Assert.That(row.FallbackLabel).IsEqualTo(second);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(GroupChatStates.Waiting, null, "Waiting for Codex to answer")]
    [Arguments(GroupChatStates.Running, null, "Codex is answering")]
    [Arguments(GroupChatStates.Unclear, null, "Codex stopped without a clear answer")]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.NotDelivered, "Your question didn't reach Codex")]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.TurnFailed, "Codex couldn't answer")]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.HostNotResumable, "Codex's session couldn't be resumed to answer. Retry once it can.")]
    public Task A_question_to_a_guest_reads_as_one(string state, string? reason, string text) => Run(async (rig, vm) => {
        await ShowAsync(rig, "host", Turn(state, kind: GroupChatTurnKinds.Ask, reason: reason, messageId: Sent));

        await Assert.That(vm.Rows.Single().Text).IsEqualTo(text);
    });

    /// The server refuses a retry of an ask whose guest was made main, so the line offers none.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_ask_whose_guest_became_main_says_so_and_offers_no_retry() => Run(async (rig, vm) => {
        await ShowAsync(rig, "host", Turn(GroupChatStates.Failed, kind: GroupChatTurnKinds.Ask, reason: GroupChatTurnFailureCodes.RecipientBecameMain, messageId: Sent));

        var row = vm.Rows.Single();
        await Assert.That(row.Text).IsEqualTo("Codex became the main agent, so this question wasn't asked. Send it as a message instead.");
        await Assert.That(row.ActionLabel).IsNull();
        await Assert.That(row.FallbackLabel).IsNull();
    });

    /// A guest's question runs beside the main's work: it neither queues behind it nor queues it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_running_ask_queues_nothing() => Run(async (rig, vm) => {
        await ShowAsync(rig, "host", Turn(GroupChatStates.Running, kind: GroupChatTurnKinds.Ask), Turn(GroupChatStates.Waiting, participant: "host"));

        await Assert.That(vm.Rows.Select(r => r.Text)).IsEquivalentTo(new[] { "Codex is answering", "Waiting for Claude" });
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Use_latest_output_calls_accept_output_for_that_turn() => Run(async (rig, vm) => {
        var turn = Guid.NewGuid();
        rig.Client.AcceptOutputAsync(default!, default, default).ReturnsForAnyArgs(Task.FromResult(Written()));
        await ShowAsync(rig, "codex", Turn(GroupChatStates.Unclear, id: turn, messageId: Sent));

        await vm.Rows.Single().ActCommand.Execute();

        await rig.Client.Received(1).AcceptOutputAsync("g1", turn, Arg.Any<CancellationToken>());
        await rig.Client.DidNotReceiveWithAnyArgs().RetryAsync(default!, default, default);
        await Assert.That(vm.Rows).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(GroupChatStates.Unclear, false)]
    [Arguments(GroupChatStates.Failed, true)]
    public Task Retry_calls_retry_for_that_turn(string state, bool primary) => Run(async (rig, vm) => {
        var turn = Guid.NewGuid();
        rig.Client.RetryAsync(default!, default, default).ReturnsForAnyArgs(Task.FromResult(Written()));
        await ShowAsync(rig, "codex", Turn(state, kind: GroupChatTurnKinds.Ask, id: turn, reason: GroupChatTurnFailureCodes.AgentStopped, messageId: Sent));

        var row = vm.Rows.Single();
        await (primary ? row.ActCommand : row.FallbackCommand!).Execute();

        await rig.Client.Received(1).RetryAsync("g1", turn, Arg.Any<CancellationToken>());
        await Assert.That(vm.Rows).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(GroupChatCallKind.Refused, GroupChatRefusalCodes.TurnNotRetryable, "That turn has already moved on, so it can't be retried.")]
    [Arguments(GroupChatCallKind.Refused, GroupChatRefusalCodes.DaemonOffline, "mac-mini is offline. Try again once it reconnects.")]
    [Arguments(GroupChatCallKind.Unknown, null, "Couldn't reach kcap. Try again.")]
    public Task A_refused_action_says_why_and_keeps_the_line(GroupChatCallKind kind, string? code, string expected) => Run(async (rig, vm) => {
        rig.Client.RetryAsync(default!, default, default).ReturnsForAnyArgs(Task.FromResult(new GroupChatCall<GroupChatWriteResponseDto>(kind, null, code)));
        await ShowAsync(rig, "codex", Turn(GroupChatStates.Failed, kind: GroupChatTurnKinds.Ask, reason: GroupChatTurnFailureCodes.AgentStopped, messageId: Sent));

        await vm.Rows.Single().ActCommand.Execute();

        var row = vm.Rows.Single();
        await Assert.That(row.Text).IsEqualTo(expected);
        await Assert.That(row.ActionLabel).IsEqualTo("Retry");
    });

    /// The server retries a main turn only on its own participant while it is main; after a switch the message is drafted instead.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_failed_turn_of_a_former_main_is_drafted_not_retried() => Run(async (rig, vm) => {
        await ShowAsync(rig, "host", Turn(GroupChatStates.Failed, reason: GroupChatTurnFailureCodes.AgentStopped, messageId: Sent));

        await Assert.That(vm.Rows.Single().ActionLabel).IsEqualTo(GroupTurnsViewModel.ResendAction);
    });
}
