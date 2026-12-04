using System.Collections.Frozen;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using Capacitor.App.Services;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;
using DynamicData;
using NSubstitute;
using TUnit.Assertions.Enums;
using static Capacitor.App.Tests.Unit.ViewModels.GroupChats.GroupChatRig;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

/// The work-context pane lists a group's agents, makes one main, and opens an agent's own session read-only.
public class GroupParticipantsViewModelTests {
    static Task Run(Func<Task> body) => AvaloniaSession.WithImmediateRxScheduler(body);

    static GroupParticipantsViewModel Participants(GroupChatRig rig) => new(rig.Session, rig.Client, HostedHarnessCatalog.LabelFor);

    static GroupChatParticipantDto Guest(string id, string vendor, string state, string model = "", bool isMain = false, string? sessionId = null,
            params string[] earlier) => new() {
        ParticipantId = id, Vendor = vendor, Model = model, IsMain = isMain, State = state, AgentId = $"agent-{id}",
        SessionId = sessionId, EarlierSessionIds = earlier,
    };

    static GroupChatDetailDto With(string groupState = GroupChatStates.Open, GroupChatTurnDto[]? turns = null, params GroupChatParticipantDto[] guests) =>
        DetailWith("host", groupState, turns ?? []) with { Participants = [DetailWith("host").Participants[0], .. guests] };

    static async Task<GroupParticipantsViewModel> ReadyAsync(GroupChatRig rig) {
        var vm = Participants(rig);
        await rig.ReadyAsync();
        await Until(() => vm.IsGroup);
        return vm;
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_section_is_absent_outside_a_group() => Run(async () => {
        using var rig = new GroupChatRig(listedGroup: null);
        using var vm = Participants(rig);
        rig.Connect();

        await Assert.That(vm.IsGroup).IsFalse();
        await Assert.That(vm.ShowsSection).IsFalse();
        await Assert.That(vm.Rows).IsEmpty();
        await Assert.That(rig.Lane.GroupChatSubscribes).IsEmpty();
    });

    /// Outside a group the section shows only where Invite is offered, listing the host alone as main.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_plain_session_lists_the_host_beside_invite() => Run(async () => {
        using var rig = new GroupChatRig(listedGroup: null);
        var offered = new BehaviorSubject<bool>(true);
        using var invite = new InviteChoicesViewModel(rig.Session, rig.Client,
            Observable.Return<IReadOnlyList<DaemonInfo>>([new DaemonInfo { Name = "mac-mini", OwnerUserId = "me", Connected = true, SupportedVendors = ["claude", "codex"] }]),
            Observable.Return<string?>("me"),
            Observable.Return<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>>(FrozenDictionary<string, IReadOnlyList<ModelChoice>>.Empty),
            new PlainSessionInvite("a1", offered, Observable.Return("mac-mini")));
        using var vm = new GroupParticipantsViewModel(rig.Session, rig.Client, HostedHarnessCatalog.LabelFor, invite);
        rig.Connect();
        await Until(() => vm.ShowsSection);

        await Assert.That(vm.IsGroup).IsFalse();
        await Assert.That(vm.Rows.Select(r => (r.Label, r.IsMain, r.CanMakeMain, r.CanLeave))).IsEquivalentTo([("Claude Code", true, false, false)]);

        offered.OnNext(false);
        await Until(() => !vm.ShowsSection);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Rows_show_who_is_main_and_who_can_become_it() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Detail = With(guests: [
            Guest("codex", "codex", GroupChatStates.Live, model: "gpt-5", sessionId: "s-codex"),
            Guest("gemini", "gemini", GroupChatStates.Left),
        ]);
        using var vm = await ReadyAsync(rig);

        await Assert.That(vm.Rows.Select(r => r.Label)).IsEquivalentTo(["Claude Code · opus", "Codex · gpt-5", "Gemini"], CollectionOrdering.Matching);
        await Assert.That(vm.Rows.Select(r => r.IsMain)).IsEquivalentTo([true, false, false], CollectionOrdering.Matching);
        await Assert.That(vm.Rows.Select(r => r.CanMakeMain)).IsEquivalentTo([false, true, false], CollectionOrdering.Matching);
        await Assert.That(vm.Rows[1].MakeMainName).IsEqualTo("Make Codex the main agent");

        rig.Detail = rig.Detail with { State = GroupChatStates.Closed };
        rig.Nudge();
        await Until(() => !vm.Rows[1].CanMakeMain);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(GroupChatStates.Invited, false, "Invited")]
    [Arguments(GroupChatStates.Launching, false, "Starting")]
    [Arguments(GroupChatStates.Live, false, "")]
    [Arguments(GroupChatStates.Stopped, false, "Stopped")]
    [Arguments(GroupChatStates.Left, false, "Left")]
    [Arguments(GroupChatStates.Failed, false, "Codex couldn't join")]
    [Arguments(GroupChatStates.Live, true, "Joining")]
    public Task A_participants_state_reads_as(string state, bool introducing, string expected) => Run(async () => {
        using var rig = new GroupChatRig();
        var turns = introducing ? new[] { Turn(GroupChatStates.Running, kind: GroupChatTurnKinds.Introduce) } : [];
        rig.Detail = With(turns: turns, guests: Guest("codex", "codex", state));
        using var vm = await ReadyAsync(rig);

        await Assert.That(vm.Rows[1].StateText).IsEqualTo(expected);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Make_main_calls_the_route() => Run(async () => {
        using var rig = new GroupChatRig();
        using var vm = await ReadyAsync(rig);

        await vm.Rows[1].MakeMainCommand.Execute();

        await rig.Client.Received(1).MakeMainAsync("g1", "codex", Arg.Any<CancellationToken>());
        await Assert.That(vm.Rows[1].Refusal).IsNull();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_refused_switch_reads_in_its_row() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Client.MakeMainAsync(default!, default!, default).ReturnsForAnyArgs(
            Task.FromResult(new GroupChatCall<GroupChatWriteResponseDto>(GroupChatCallKind.Refused, null, GroupChatRefusalCodes.DaemonOffline)));
        using var vm = await ReadyAsync(rig);

        await vm.Rows[1].MakeMainCommand.Execute();

        await Assert.That(vm.Rows[1].Refusal).IsEqualTo(GroupChatCopy.Refusal(GroupChatRefusalCodes.DaemonOffline, "Codex", "mac-mini"));
        await Assert.That(vm.Rows[0].Refusal).IsNull();
    });

    /// The host can be removed only once another agent runs as main: otherwise its leave would leave no running agent.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments("host", GroupChatStates.Live, false)]
    [Arguments("codex", GroupChatStates.Launching, false)]
    [Arguments("codex", GroupChatStates.Live, true)]
    public Task The_host_can_be_removed_once_another_agent_runs_as_main(string main, string mainState, bool removable) => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Detail = DetailWith(main) with {
            Participants = [.. DetailWith(main).Participants.Select(p => p.IsMain ? p with { State = mainState } : p)],
        };
        using var vm = await ReadyAsync(rig);

        await Assert.That(vm.Rows.Single(r => r.ParticipantId == "host").CanLeave).IsEqualTo(removable);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Leave_calls_the_route_and_is_absent_for_the_main() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Client.LeaveAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Written()));
        rig.Detail = DetailWith("codex") with {
            Participants = [.. DetailWith("codex").Participants, Guest("gemini", "gemini", GroupChatStates.Live),
                Guest("kiro", "kiro", GroupChatStates.Failed), Guest("pi", "pi", GroupChatStates.Left)],
        };
        using var vm = await ReadyAsync(rig);

        await Assert.That(vm.Rows.Select(r => (r.ParticipantId, r.CanLeave))).IsEquivalentTo(
            [("host", true), ("codex", false), ("gemini", true), ("kiro", true), ("pi", false)], CollectionOrdering.Matching);
        await Assert.That(vm.Rows[2].LeaveName).IsEqualTo("Remove Gemini from this conversation");

        await vm.Rows[2].LeaveCommand.Execute();

        await rig.Client.Received(1).LeaveAsync("g1", "gemini", Arg.Any<CancellationToken>());
        await Assert.That(vm.Rows[2].Refusal).IsNull();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(GroupChatCallKind.Refused, GroupChatRefusalCodes.HostCannotLeave, "The agent this conversation started with can't leave it.")]
    [Arguments(GroupChatCallKind.Refused, GroupChatRefusalCodes.GroupClosed, "This conversation is closed.")]
    [Arguments(GroupChatCallKind.Refused, GroupChatRefusalCodes.ParticipantUnknown, null)]
    [Arguments(GroupChatCallKind.Refused, "something_new", "Couldn't remove Codex. Try again.")]
    [Arguments(GroupChatCallKind.Unknown, null, "Couldn't remove Codex. Try again.")]
    public Task A_refused_leave_reads_in_its_row(GroupChatCallKind kind, string? code, string? expected) => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Client.LeaveAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(new GroupChatCall<GroupChatWriteResponseDto>(kind, null, code)));
        using var vm = await ReadyAsync(rig);

        await vm.Rows[1].LeaveCommand.Execute();

        await Assert.That(vm.Rows[1].Refusal).IsEqualTo(expected);
    });

    /// A guest goes by its group name, as the timeline and the picker show it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_guest_row_shows_its_group_name() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Detail = With(guests: [
            Guest("codex", "codex", GroupChatStates.Live, model: "gpt-5") with { Display = "Codex" },
            Guest("codex2", "codex", GroupChatStates.Live, model: "gpt-5") with { Display = "Codex 2" },
        ]);
        using var vm = await ReadyAsync(rig);

        await Assert.That(vm.Rows[2].Label).IsEqualTo("Codex 2 · gpt-5");
        await Assert.That(vm.Rows[2].LeaveName).IsEqualTo("Remove Codex 2 from this conversation");
    });

    /// A remove that could not reach the server may still land, as a later click does; once a re-read shows the guest gone,
    /// the stale refusal goes with it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_failed_remove_says_nothing_once_the_guest_has_left() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Client.LeaveAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(new GroupChatCall<GroupChatWriteResponseDto>(GroupChatCallKind.Unknown)));
        using var vm = await ReadyAsync(rig);
        await vm.Rows[1].LeaveCommand.Execute();
        await Assert.That(vm.Rows[1].Refusal).IsNotNull();

        rig.Detail = rig.Detail with { Participants = [.. rig.Detail.Participants.Select(p => p.ParticipantId == "codex" ? p with { State = GroupChatStates.Left } : p)] };
        rig.Nudge();
        await Until(() => vm.Rows[1].StateText == "Left");

        await Assert.That(vm.Rows[1].Refusal).IsNull();
    });

    /// A re-read that lands while Make main is in flight keeps the row: its button stays disabled and the refusal lands on it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_reread_during_make_main_keeps_the_row_and_its_refusal() => Run(async () => {
        using var rig = new GroupChatRig();
        var made = new TaskCompletionSource<GroupChatCall<GroupChatWriteResponseDto>>();
        rig.Client.MakeMainAsync(default!, default!, default).ReturnsForAnyArgs(made.Task);
        using var vm = await ReadyAsync(rig);
        var row = vm.Rows[1];

        var call = row.MakeMainCommand.Execute().ToTask();
        var reads = rig.Client.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.GetAsync));
        rig.Nudge();
        await Until(() => rig.Client.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.GetAsync)) > reads);
        await Task.Delay(20);
        await Assert.That(vm.Rows[1]).IsSameReferenceAs(row);
        await Assert.That(await vm.Rows[1].MakeMainCommand.CanExecute.FirstAsync()).IsFalse();

        made.SetResult(new(GroupChatCallKind.Refused, null, GroupChatRefusalCodes.DaemonOffline));
        await call;
        rig.Nudge();
        await Task.Delay(20);

        await Assert.That(vm.Rows[1]).IsSameReferenceAs(row);
        await Assert.That(vm.Rows[1].Refusal).IsEqualTo(GroupChatCopy.Refusal(GroupChatRefusalCodes.DaemonOffline, "Codex", "mac-mini"));
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Earlier_sessions_are_listed_after_the_current_one() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Detail = With(guests: Guest("codex", "codex", GroupChatStates.Live, sessionId: "s-codex", earlier: ["s-codex-1", "s-codex-2"]));
        using var vm = await ReadyAsync(rig);
        var opened = new List<(string, string)>();
        vm.LinkedSessionOpened += (id, title) => opened.Add((id, title));

        var sessions = vm.Rows[1].Sessions;
        await Assert.That(sessions.Select(s => s.SessionId)).IsEquivalentTo(["s-codex", "s-codex-1", "s-codex-2"], CollectionOrdering.Matching);
        await Assert.That(sessions.Select(s => s.Label))
            .IsEquivalentTo(["Current session", "Earlier session 1", "Earlier session 2"], CollectionOrdering.Matching);
        await Assert.That(sessions.Select(s => s.ActionText))
            .IsEquivalentTo(["Open session", "Earlier session 1", "Earlier session 2"], CollectionOrdering.Matching);

        await vm.Rows[1].OpenSessionCommand.Execute("s-codex-2");
        await Assert.That(opened).IsEquivalentTo([("s-codex-2", "Codex · Earlier session 2")]);
        await Assert.That(vm.VendorOf("s-codex-2")).IsEqualTo("codex");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_linked_session_opens_read_only() => AvaloniaSession.RunOnUiAsync(async () => {
        using var rig = new GroupChatRig();
        using var host = new RemoteHost();
        var workspace = host.New("a1", "s-host");
        try {
            workspace.WorkContext.Participants = await ReadyAsync(rig);

            await workspace.WorkContext.Participants.Rows[1].OpenSessionCommand.Execute("s-codex");

            var pane = workspace.LinkedSession!;
            await Assert.That(pane.Title).IsEqualTo("Codex · gpt-5");
            await Assert.That(pane.Chat.ShowsComposer).IsFalse();
            await Assert.That(pane.Chat.ReadOnlyNotice).IsEqualTo(LinkedSessionPaneViewModel.Notice);
            await Assert.That(pane.Chat.ContinueWith).IsNull();

            await pane.BackCommand.Execute();
            await Assert.That(workspace.LinkedSession).IsNull();

            await workspace.WorkContext.Participants.Rows[1].OpenSessionCommand.Execute("s-codex");
            var row = host.Directory.Rows.Lookup("remote:a1").Value;
            host.Directory.Rows.AddOrUpdate(row with { SessionId = "s-next" });
            await GroupChatRig.Until(() => workspace.LinkedSession is null);
        } finally {
            workspace.WorkContext.Participants?.Dispose();
            await workspace.TeardownAsync();
        }
    });
}
