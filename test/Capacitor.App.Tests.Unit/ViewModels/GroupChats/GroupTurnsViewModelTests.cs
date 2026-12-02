using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using DynamicData;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Client.GroupChats;
using Capacitor.Models.Transcripts.ContextLog;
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
                    Author = new() { Kind = "user", Id = "u1", Display = "Roman" },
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

    static GroupChatDetailDto WithHost(GroupChatDetailDto detail, string hostState) =>
        detail with { Participants = [.. detail.Participants.Select(p => p.IsHost ? p with { State = hostState } : p)] };

    static string Label(string vendor) => vendor switch { "claude" => "Claude", "codex" => "Codex", _ => vendor };

    static Task Run(Func<Fixture, Task> body) => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var fixture = new Fixture();
        await body(fixture);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(GroupChatStates.Waiting, null, true, "Queued for Codex", "Cancel")]
    [Arguments(GroupChatStates.Waiting, null, false, "Waiting for Codex", "Cancel")]
    [Arguments(GroupChatStates.Waiting, GroupChatTurnWaitReasons.Queued, true, "Queued behind Claude's current turn", "Cancel")]
    [Arguments(GroupChatStates.Waiting, GroupChatTurnWaitReasons.Queued, false, "Queued behind another turn", "Cancel")]
    [Arguments(GroupChatStates.Running, null, false, "Codex is working", "Stop")]
    [Arguments(GroupChatStates.Held, null, false, "Waiting for approval", "Cancel")]
    [Arguments(GroupChatStates.Unclear, GroupChatUnclearReasons.Inactivity, false, "Codex stopped without a clear finish", "Use latest output")]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.LaunchFailed, false, "Codex couldn't start", "Retry")]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.NotDelivered, false, "Your message didn't reach Codex", "Retry")]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.AgentStopped, false, "Codex stopped before answering", "Retry")]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.SessionMoved, false, "Codex moved to another session before answering", "Retry")]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.GroupClosed, false, "The conversation closed before Codex answered", null)]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.TurnFailed, false, "Codex couldn't finish", "Retry")]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.SliceUnavailable, false, "Codex didn't answer", "Retry")]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.HostNotResumable, false, "Codex couldn't be resumed with the conversation's tools, so it kept its own session. Send again to use it as it is.", "Retry")]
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
            await Assert.That(row.ActionName).IsEqualTo(expectedAction switch {
                null => null,
                GroupTurnsViewModel.ResendAction => "Edit and resend your message to Codex",
                GroupTurnsViewModel.RetryAction => "Retry Codex's turn",
                GroupTurnsViewModel.UseLatestAction => "Use Codex's latest output",
                _ => $"{expectedAction} Codex's turn",
            });
            await Assert.That(row.IsRunning).IsEqualTo(state == GroupChatStates.Running);
        });

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(GroupChatTurnKinds.Main, GroupChatTurnWaitReasons.AgentBusy, "Codex is still finishing its last turn")]
    [Arguments(GroupChatTurnKinds.Main, GroupChatTurnWaitReasons.QuestionOpen, "Waiting for your answer to Codex's question")]
    [Arguments(GroupChatTurnKinds.Main, GroupChatTurnWaitReasons.DaemonOffline, "Your daemon is offline")]
    [Arguments(GroupChatTurnKinds.Ask, GroupChatTurnWaitReasons.AgentBusy, "Codex is still finishing its last turn")]
    [Arguments(GroupChatTurnKinds.Main, "some_future_reason", "Waiting for Codex")]
    public Task A_waiting_turn_says_why_it_waits(string kind, string reason, string expected) => Run(async f => {
        await f.ShowAsync(Turn(GroupChatStates.Waiting, kind: kind, reason: reason, messageId: Sent));

        var row = f.Vm.Rows.Single();
        await Assert.That(row.Text).IsEqualTo(expected);
        await Assert.That(row.ActionLabel).IsEqualTo("Cancel");
    });

    /// <summary>A queued turn names an agent only when every open turn ahead of it is that agent's running turn: one held
    /// for approval or still waiting ahead may be what it queues behind, whoever else happens to be running.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(GroupChatStates.Held, "Queued behind another turn")]
    [Arguments(GroupChatStates.Waiting, "Queued behind another turn")]
    [Arguments(GroupChatStates.Running, "Queued behind Claude's current turn")]
    public Task A_queued_turn_names_only_the_running_turn_it_waits_behind(string aheadState, string expected) => Run(async f => {
        await f.ShowAsync(
            Turn(GroupChatStates.Running, participant: "host", kind: GroupChatTurnKinds.Ask),
            Turn(aheadState, participant: "host"),
            Turn(GroupChatStates.Waiting, reason: GroupChatTurnWaitReasons.Queued, messageId: Sent));

        await Assert.That(f.Vm.Rows[^1].Text).IsEqualTo(expected);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(GroupChatTurnKinds.Main, GroupChatTurnBlockers.Permission, "Codex is waiting for your approval")]
    [Arguments(GroupChatTurnKinds.Main, GroupChatTurnBlockers.Question, "Codex is waiting for your answer")]
    [Arguments(GroupChatTurnKinds.Ask, GroupChatTurnBlockers.Permission, "Codex is waiting for your approval")]
    [Arguments(GroupChatTurnKinds.Ask, GroupChatTurnBlockers.Question, "Codex is waiting for your answer")]
    public Task A_running_turn_blocked_on_the_user_reads_as_waiting_for_them(string kind, string blocker, string expected) => Run(async f => {
        await f.ShowAsync(Turn(GroupChatStates.Running, kind: kind, messageId: Sent) with { BlockedOn = blocker });

        var row = f.Vm.Rows.Single();
        await Assert.That(row.Text).IsEqualTo(expected);
        await Assert.That(row.ActionLabel).IsEqualTo(GroupTurnsViewModel.StopAction);
        await Assert.That(row.IsRunning).IsFalse();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_turn_names_its_agent_as_the_group_does() => Run(async f => {
        var page = f.Rig.Pages.Dequeue();
        f.Rig.Pages.Enqueue(page with {
            Entries = [.. page.Entries, new() {
                Cursor = "2", Kind = GroupChatEntryKinds.Message, At = T0, MessageId = Guid.NewGuid(), Text = "hi",
                Author = new() { Kind = LogAuthorKinds.Agent, Id = "claude2", Display = "Claude 2", Vendor = "claude" }, ParticipantId = "claude2",
            }],
        });
        var detail = DetailWith("claude2", GroupChatStates.Open, Turn(GroupChatStates.Running, participant: "claude2", messageId: Sent));
        f.Rig.Detail = detail with {
            Participants = [.. detail.Participants, new() {
                ParticipantId = "claude2", Vendor = "claude", Model = "opus", IsMain = true, State = GroupChatStates.Live, AgentId = "a3", SessionId = "s-claude2",
            }],
        };
        await f.Rig.ReadyAsync();

        await Assert.That(f.Vm.Rows.Single().Text).IsEqualTo("Claude 2 is working");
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
        await Assert.That(row.ActionLabel).IsEqualTo("Retry");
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
        await f.ShowAsync(Turn(GroupChatStates.Refused, reason: "policy", messageId: Sent));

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

    /// A guest's failed main turn offers to hand the message to a live or resumable host; nothing else does.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.TurnFailed, "codex", GroupChatStates.Live, true)]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.LaunchFailed, "codex", GroupChatStates.Live, true)]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.AgentStopped, "codex", GroupChatStates.Stopped, true)]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.NotDelivered, "codex", GroupChatStates.Live, true)]
    [Arguments(GroupChatStates.Unclear, GroupChatUnclearReasons.Inactivity, "codex", GroupChatStates.Live, false)]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.TurnFailed, "host", GroupChatStates.Live, false)]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.TurnFailed, "codex", GroupChatStates.Left, false)]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.SessionMoved, "codex", GroupChatStates.Live, false)]
    [Arguments(GroupChatStates.Failed, GroupChatTurnFailureCodes.HostNotResumable, "codex", GroupChatStates.Live, false)]
    [Arguments(GroupChatStates.Refused, "policy", "codex", GroupChatStates.Live, false)]
    public Task Only_a_guests_failed_turn_offers_the_host(string state, string reason, string participant, string hostState, bool offered) =>
        Run(async f => {
            f.Rig.Detail = WithHost(DetailWith("codex", GroupChatStates.Open, Turn(state, participant: participant, reason: reason, messageId: Sent)), hostState);
            await f.Rig.ReadyAsync();

            var row = f.Vm.Rows.Single();
            await Assert.That(row.FallbackLabel == "Continue with Claude").IsEqualTo(offered);
            await Assert.That(row.FallbackName == "Continue with Claude in place of Codex").IsEqualTo(offered);
        });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_message_another_agent_wrote_is_not_offered_to_the_host() => Run(async f => {
        var page = f.Rig.Pages.Dequeue();
        f.Rig.Pages.Enqueue(page with {
            Entries = [page.Entries[0] with { Author = new() { Kind = "agent", Id = "a1", Display = "Claude" } }],
        });
        await f.ShowAsync(Turn(GroupChatStates.Failed, reason: GroupChatTurnFailureCodes.TurnFailed, messageId: Sent));

        await Assert.That(f.Vm.Rows.Single().HasFallback).IsFalse();
    });

    /// Once handed to the host, the failed line stays gone through the detail changes the hand-off itself causes.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Continuing_with_the_host_makes_it_main_then_sends_the_message_once() => Run(async f => {
        var failed = Turn(GroupChatStates.Failed, reason: GroupChatTurnFailureCodes.TurnFailed, messageId: Sent);
        await f.ShowAsync(failed);

        await f.Vm.Rows.Single().FallbackCommand!.Execute();

        var calls = f.Rig.Client.ReceivedCalls().Select(c => c.GetMethodInfo().Name)
            .Where(n => n is nameof(IGroupChatClient.MakeMainAsync) or nameof(IGroupChatClient.PostAsync)).ToList();
        await Assert.That(calls).IsEquivalentTo([nameof(IGroupChatClient.MakeMainAsync), nameof(IGroupChatClient.PostAsync)], CollectionOrdering.Matching);
        await f.Rig.Client.Received(1).MakeMainAsync("g1", "host", Arg.Any<CancellationToken>());
        await f.Rig.Client.Received(1).PostAsync("g1",
            Arg.Is<PostGroupChatMessageRequestDto>(r => r.Text == "please fix the build" && r.MessageId != Sent), Arg.Any<CancellationToken>());
        await Assert.That(f.Vm.Rows).IsEmpty();

        f.Rig.Detail = DetailWith("host", GroupChatStates.Open, failed, Turn(GroupChatStates.Waiting, participant: "host"));
        f.Rig.Nudge();
        await Until(() => f.Vm.Rows.Count == 1);
        await Assert.That(f.Vm.Rows.Single().Text).IsEqualTo("Waiting for Claude");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_double_click_hands_the_message_over_once() => Run(async f => {
        var gate = new TaskCompletionSource<GroupChatCall<GroupChatWriteResponseDto>>();
        f.Rig.Client.MakeMainAsync(default!, default!, default).ReturnsForAnyArgs(gate.Task);
        await f.ShowAsync(Turn(GroupChatStates.Failed, reason: GroupChatTurnFailureCodes.TurnFailed, messageId: Sent));
        var command = f.Vm.Rows.Single().FallbackCommand!;

        var both = Task.WhenAll(command.Execute().ToTask(), command.Execute().ToTask());
        gate.SetResult(Written());
        await both;

        await f.Rig.Client.ReceivedWithAnyArgs(1).MakeMainAsync(default!, default!, default);
        await f.Rig.Client.ReceivedWithAnyArgs(1).PostAsync(default!, default!, default);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_unknown_post_is_retried_with_the_same_id() => Run(async f => {
        var answers = new Queue<GroupChatCallKind>([GroupChatCallKind.Unknown, GroupChatCallKind.Ok]);
        f.Rig.Client.PostAsync(default!, default!, default).ReturnsForAnyArgs(_ =>
            Task.FromResult(new GroupChatCall<GroupChatWriteResponseDto>(answers.Dequeue(), new() { GroupId = "g1" })));
        await f.ShowAsync(Turn(GroupChatStates.Failed, reason: GroupChatTurnFailureCodes.TurnFailed, messageId: Sent));

        await f.Vm.Rows.Single().FallbackCommand!.Execute();

        var ids = f.Rig.Client.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.PostAsync))
            .Select(c => ((PostGroupChatMessageRequestDto)c.GetArguments()[1]!).MessageId).ToList();
        await Assert.That(ids.Count).IsEqualTo(2);
        await Assert.That(ids.Distinct().Count()).IsEqualTo(1);
        await Assert.That(f.Vm.Rows).IsEmpty();
    });

    /// A switch that did not happen keeps the offer so the user can try again; its line says why.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(GroupChatCallKind.Refused, GroupChatRefusalCodes.HostNotResumable, "Couldn't continue with Claude: its session has stopped and can't be resumed.")]
    [Arguments(GroupChatCallKind.Refused, GroupChatRefusalCodes.DaemonOffline, "mac-mini is offline. Try again once it reconnects.")]
    [Arguments(GroupChatCallKind.Refused, GroupChatRefusalCodes.AgentNotEligible, "Couldn't continue with Claude. Try again.")]
    [Arguments(GroupChatCallKind.Refused, GroupChatRefusalCodes.VendorNotAdvertised, "Couldn't continue with Claude. Try again.")]
    [Arguments(GroupChatCallKind.Unknown, null, "Couldn't continue with Claude. Try again.")]
    public Task A_failed_switch_sends_nothing_says_why_and_keeps_the_offer(GroupChatCallKind kind, string? code, string expected) => Run(async f => {
        f.Rig.Client.MakeMainAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(
            new GroupChatCall<GroupChatWriteResponseDto>(kind, null, code)));
        await f.ShowAsync(Turn(GroupChatStates.Failed, reason: GroupChatTurnFailureCodes.AgentStopped, messageId: Sent));

        await f.Vm.Rows.Single().FallbackCommand!.Execute();

        await f.Rig.Client.DidNotReceiveWithAnyArgs().PostAsync(default!, default!, default);
        var row = f.Vm.Rows.Single();
        await Assert.That(row.Text).IsEqualTo(expected);
        await Assert.That(row.HasFallback).IsTrue();
        await Assert.That(row.ActionLabel).IsEqualTo("Retry");

        f.Rig.Client.MakeMainAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Written()));
        await row.FallbackCommand!.Execute();
        await f.Rig.Client.ReceivedWithAnyArgs(1).PostAsync(default!, default!, default);
    });

    /// After the switch, a refused post leaves the reason and no second offer: the host is already main.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_refused_post_after_the_switch_says_why_and_offers_nothing_more() => Run(async f => {
        f.Rig.Client.PostAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(
            new GroupChatCall<GroupChatWriteResponseDto>(GroupChatCallKind.Refused, null, GroupChatRefusalCodes.GroupClosed)));
        await f.ShowAsync(Turn(GroupChatStates.Failed, reason: GroupChatTurnFailureCodes.TurnFailed, messageId: Sent));

        await f.Vm.Rows.Single().FallbackCommand!.Execute();

        var row = f.Vm.Rows.Single();
        await Assert.That(row.Text).IsEqualTo("This conversation is closed.");
        await Assert.That(row.HasFallback).IsFalse();
        await Assert.That(row.FallbackCommand).IsNull();
    });

    /// <summary>The timeline already says the guest joined, so the banner says what its introduction is doing: starting
    /// until its session takes the introduction, then introducing itself.</summary>
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(GroupChatStates.Waiting, "Codex is starting")]
    [Arguments(GroupChatStates.Running, "Codex is introducing itself")]
    public Task A_joining_guest_reads_as_what_its_introduction_does_and_the_introduction_never_shows(string state, string banner) => Run(async f => {
        await f.ShowAsync(Turn(state, kind: GroupChatTurnKinds.Introduce, messageId: Guid.Empty),
            Turn(GroupChatStates.Waiting, messageId: Sent));

        await Assert.That(f.Vm.Rows.Select(r => r.Text)).IsEquivalentTo([banner, "Waiting for Codex"], CollectionOrdering.Matching);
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
    public Task A_running_turn_clears_once_its_agent_is_back_at_the_prompt() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var rig = new GroupChatRig();
        var seam = new GroupChatSeam(rig.Session, rig.Directory);
        using var vm = new GroupTurnsViewModel(rig.Session, rig.Client, Label, _ => { }, seam);
        rig.Detail = DetailWith("codex", GroupChatStates.Open, Turn(GroupChatStates.Waiting));
        rig.Directory.Rows.AddOrUpdate(GuestRow("a2", "codex") with { AwaitingInput = true });
        await rig.ReadyAsync();
        await Assert.That(vm.Rows.Select(r => r.Text)).IsEquivalentTo(["Waiting for Codex"]);

        rig.Directory.Rows.AddOrUpdate(GuestRow("a2", "codex") with { AwaitingInput = false });
        await Assert.That(vm.Rows.Select(r => r.Text)).IsEquivalentTo(["Waiting for Codex"]);

        rig.Directory.Rows.AddOrUpdate(GuestRow("a2", "codex") with { AwaitingInput = true });
        await Until(() => vm.Rows.Count == 0);
    });

    /// The server tells nothing when an agent raises a prompt, so a cached turn can read unblocked while its agent sits at
    /// one: idle counts as answered only once a read made after the agent went idle shows the turn unblocked.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_idle_agent_reads_answered_only_after_a_reread_shows_its_turn_unblocked() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var rig = new GroupChatRig();
        var seam = new GroupChatSeam(rig.Session, rig.Directory);
        using var vm = new GroupTurnsViewModel(rig.Session, rig.Client, Label, _ => { }, seam);
        var turnId = Guid.NewGuid();
        rig.Detail = DetailWith("codex", GroupChatStates.Open, Turn(GroupChatStates.Running, id: turnId));
        rig.Directory.Rows.AddOrUpdate(GuestRow("a2", "codex") with { AwaitingInput = false });
        await rig.ReadyAsync();
        await Assert.That(vm.Rows.Select(r => r.Text)).IsEquivalentTo(["Codex is working"]);

        rig.Detail = DetailWith("codex", GroupChatStates.Open, Turn(GroupChatStates.Running, id: turnId) with { BlockedOn = GroupChatTurnBlockers.Permission });
        rig.Directory.Rows.AddOrUpdate(GuestRow("a2", "codex") with { AwaitingInput = true });
        await Until(() => vm.Rows.Select(r => r.Text).SequenceEqual(["Codex is waiting for your approval"]));

        rig.Detail = DetailWith("codex", GroupChatStates.Open, Turn(GroupChatStates.Running, id: turnId));
        rig.Nudge();
        await Until(() => vm.Rows.Count == 0);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_turn_blocked_on_the_user_stays_while_its_agent_sits_at_the_prompt() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var rig = new GroupChatRig();
        var seam = new GroupChatSeam(rig.Session, rig.Directory);
        using var vm = new GroupTurnsViewModel(rig.Session, rig.Client, Label, _ => { }, seam);
        rig.Detail = DetailWith("codex", GroupChatStates.Open, Turn(GroupChatStates.Running) with { BlockedOn = GroupChatTurnBlockers.Permission });
        rig.Directory.Rows.AddOrUpdate(GuestRow("a2", "codex") with { AwaitingInput = false });
        await rig.ReadyAsync();

        rig.Directory.Rows.AddOrUpdate(GuestRow("a2", "codex") with { AwaitingInput = true });
        await Assert.That(vm.Rows.Select(r => r.Text)).IsEquivalentTo(["Codex is waiting for your approval"]);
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
