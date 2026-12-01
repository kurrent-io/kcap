using System.Reactive.Linq;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Remote.Models;
using NSubstitute;
using TUnit.Assertions.Enums;
using static Capacitor.App.Tests.Unit.ViewModels.GroupChats.GroupChatRig;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

/// Each open or unresolved group turn reads as one line above the composer, with the one action it allows.
public class GroupTurnsViewModelTests {
    static readonly Guid Sent = Guid.NewGuid();

    sealed class Fixture : IDisposable {
        public readonly GroupChatRig Rig = new();
        public readonly List<string> Drafts = [];
        public readonly GroupTurnsViewModel Vm;

        public Fixture() {
            Rig.Pages.Enqueue(new() {
                Entries = [new() {
                    Cursor = "1", Kind = GroupChatEntryKinds.Message, At = T0, MessageId = Sent, Text = "please fix the build",
                }],
            });
            Vm = new GroupTurnsViewModel(Rig.Session, Rig.Client, Label, Drafts.Add);
        }

        public async Task ShowAsync(params GroupChatTurnDto[] turns) {
            Rig.Detail = DetailWith("codex", GroupChatStates.Open, turns);
            await Rig.ReadyAsync();
        }

        public void Dispose() {
            Vm.Dispose();
            Rig.Dispose();
        }
    }

    static string Label(string vendor) => vendor switch { "claude" => "Claude", "codex" => "Codex", _ => vendor };

    static Task Run(Func<Fixture, Task> body) => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var fixture = new Fixture();
        await body(fixture);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(GroupChatStates.Waiting, null, true, "Queued for Codex", "Cancel")]
    [Arguments(GroupChatStates.Waiting, null, false, "Waiting for Codex", "Cancel")]
    [Arguments(GroupChatStates.Running, null, false, "Codex is working", "Stop")]
    [Arguments(GroupChatStates.Held, null, false, "Waiting for approval", "Cancel")]
    [Arguments(GroupChatStates.Unclear, GroupChatUnclearReasons.Inactivity, false, "Codex stopped without a clear finish", "Edit and resend")]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.LaunchFailed, false, "Codex couldn't start", "Edit and resend")]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.NotDelivered, false, "Your message didn't reach Codex", "Edit and resend")]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.AgentStopped, false, "Codex stopped before answering", "Edit and resend")]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.SessionMoved, false, "Codex moved to another session before answering", "Edit and resend")]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.GroupClosed, false, "The conversation closed before Codex answered", null)]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.TurnFailed, false, "Codex couldn't finish", "Edit and resend")]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.SliceUnavailable, false, "Codex didn't answer", "Edit and resend")]
    [Arguments(GroupChatStates.Refused, "policy", false, "Codex can't take messages right now", "Edit and resend")]
    public Task Each_state_reads_as_its_line(string state, string? reason, bool anotherRunning, string expectedText, string? expectedAction) =>
        Run(async f => {
            GroupChatTurnDto[] turns = anotherRunning
                ? [Turn(GroupChatStates.Running, participant: "host"), Turn(state, reason: reason, messageId: Sent)]
                : [Turn(state, reason: reason, messageId: Sent)];
            await f.ShowAsync(turns);

            var row = f.Vm.Rows[^1];
            await Assert.That(row.Text).IsEqualTo(expectedText);
            await Assert.That(row.ActionLabel).IsEqualTo(expectedAction);
            await Assert.That(row.IsRunning).IsEqualTo(state == GroupChatStates.Running);
        });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_failed_turn_shows_its_reason() => Run(async f => {
        var failed = Guid.NewGuid();
        var page = f.Rig.Pages.Dequeue();
        f.Rig.Pages.Enqueue(page with {
            Entries = [.. page.Entries, new() { Cursor = "2", Kind = GroupChatEntryKinds.TurnFailed, At = T0, TurnId = failed, Text = "usage limit reached" }],
        });
        await f.ShowAsync(Turn(GroupChatStates.Failed, reason: GroupChatTurnFailureCodes.TurnFailed, id: failed, messageId: Sent));

        var row = f.Vm.Rows.Single();
        await Assert.That(row.Text).IsEqualTo("Codex couldn't finish: usage limit reached");
        await Assert.That(row.ActionLabel).IsEqualTo("Edit and resend");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Final_turns_show_no_row() => Run(async f => {
        await f.ShowAsync(Turn(GroupChatStates.Settled), Turn(GroupChatStates.Cancelled));

        await Assert.That(f.Vm.Rows).IsEmpty();
        await Assert.That(f.Vm.HasRows).IsFalse();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Cancel_calls_the_turn_route() => Run(async f => {
        var waiting = Guid.NewGuid();
        await f.ShowAsync(Turn(GroupChatStates.Waiting, id: waiting, messageId: Sent));

        await f.Vm.Rows.Single().ActCommand.Execute();

        await f.Rig.Client.Received(1).CancelTurnAsync("g1", waiting, Arg.Any<CancellationToken>());
        await Assert.That(f.Vm.Rows).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Edit_and_resend_drafts_and_does_not_post() => Run(async f => {
        await f.ShowAsync(Turn(GroupChatStates.Failed, reason: GroupChatTurnFailureCodes.AgentStopped, messageId: Sent));

        await f.Vm.Rows.Single().ActCommand.Execute();

        await Assert.That(f.Drafts).IsEquivalentTo(["please fix the build"]);
        await f.Rig.Client.DidNotReceiveWithAnyArgs().PostAsync(default!, default!, default);
        await Assert.That(f.Vm.Rows).IsEmpty();

        f.Rig.Nudge();
        await Until(() => f.Rig.Client.ReceivedCalls().Count(c => c.GetMethodInfo().Name == "GetAsync") == 2);
        await Assert.That(f.Vm.Rows).IsEmpty();

        f.Rig.Detail = f.Rig.Detail with { Turns = [.. f.Rig.Detail.Turns, Turn(GroupChatStates.Waiting)] };
        f.Rig.Nudge();
        await Until(() => f.Vm.Rows.Count == 2);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_joining_guest_reads_as_joining_and_its_introduction_never_shows() => Run(async f => {
        await f.ShowAsync(Turn(GroupChatStates.Running, kind: GroupChatTurnKinds.Introduce, messageId: Guid.Empty),
            Turn(GroupChatStates.Waiting, messageId: Sent));

        await Assert.That(f.Vm.Rows.Select(r => r.Text)).IsEquivalentTo(["Codex is joining", "Waiting for Codex"], CollectionOrdering.Matching);
        await Assert.That(f.Vm.Rows[0].ActionLabel).IsNull();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_failed_join_reads_as_its_sentence() => Run(async f => {
        f.Rig.Detail = DetailWith("host") with {
            Participants = [.. DetailWith("host").Participants.Select(p => p.IsHost ? p : p with { State = GroupChatStates.Failed })],
        };
        await f.Rig.ReadyAsync();

        await Assert.That(f.Vm.Rows.Select(r => r.Text)).IsEquivalentTo([GroupChatCopy.JoinFailed("Codex")]);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Without_a_group_there_are_no_rows() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var rig = new GroupChatRig(listedGroup: null);
        using var vm = new GroupTurnsViewModel(rig.Session, rig.Client, Label, _ => { });
        rig.Connect();

        await Assert.That(vm.HasRows).IsFalse();
        await Assert.That(vm.Rows).IsEmpty();
    });
}
