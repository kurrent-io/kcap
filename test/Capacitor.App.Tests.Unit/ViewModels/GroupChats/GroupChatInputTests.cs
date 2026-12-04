using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;
using NSubstitute;
using static Capacitor.App.Tests.Unit.ViewModels.GroupChats.GroupChatRig;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

/// A grouped composer posts to the group's messages route with its own message id; without a group it is the host's own input.
public class GroupChatInputTests {
    static Task Run(Func<Task> body) => AvaloniaSession.WithImmediateRxScheduler(body);

    static ServerChatInput Own(GroupChatRig rig) => new("a1", rig.Lane, Observable.Return(SessionAccessState.Established),
        new BehaviorSubject<ChatSessionInfo>(new("Running", "Running", "claude", null, null, null, false, "", "s-host")), hasTerminal: true);

    static async Task<GroupChatInput> Grouped(GroupChatRig rig) {
        var input = new GroupChatInput(Own(rig), rig.Session, rig.Client, HostedHarnessCatalog.LabelFor);
        await rig.ReadyAsync();
        return input;
    }

    static void Answer(GroupChatRig rig, params GroupChatCallKind[] kinds) {
        var calls = new Queue<GroupChatCallKind>(kinds);
        rig.Client.PostAsync(default!, default!, default).ReturnsForAnyArgs(_ => {
            var kind = calls.Count > 0 ? calls.Dequeue() : GroupChatCallKind.Ok;
            return Task.FromResult(new GroupChatCall<GroupChatWriteResponseDto>(kind,
                kind == GroupChatCallKind.Ok ? new() { GroupId = "g1" } : null,
                kind == GroupChatCallKind.Refused ? GroupChatRefusalCodes.GroupClosed : null));
        });
    }

    static List<PostGroupChatMessageRequestDto> Posts(GroupChatRig rig) =>
        [.. rig.Client.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.PostAsync))
            .Select(c => (PostGroupChatMessageRequestDto)c.GetArguments()[1]!)];

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_grouped_send_never_calls_SendUserInput() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Epoch: 1));
        Answer(rig);
        using var input = await Grouped(rig);

        var outcome = await input.SendAsync("go on", [], default);

        await Assert.That(outcome).IsEqualTo(ChatSendOutcome.Accepted);
        await Assert.That(rig.Lane.UserInputs).IsEmpty();
        await rig.Client.Received(1).PostAsync("g1", Arg.Is<PostGroupChatMessageRequestDto>(r => r.Text == "go on"), Arg.Any<CancellationToken>());
        await Assert.That(input.Hint).IsEqualTo("Enter sends to Claude Code · Shift+Enter for a new line");
        await Assert.That(input.CanAttach).IsFalse();
        await Assert.That(input.AttachHint).IsEqualTo(GroupChatInput.AttachUnavailable);
        await Assert.That(input.CanSendKeys || input.CanResubmit || input.CanDiscardQueued).IsFalse();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_retry_after_an_unknown_outcome_reuses_the_message_id() => Run(async () => {
        using var rig = new GroupChatRig();
        Answer(rig, GroupChatCallKind.Unknown, GroupChatCallKind.Ok);
        using var input = await Grouped(rig);

        var outcome = await input.SendAsync("go on", [], default);

        var posts = Posts(rig);
        await Assert.That(outcome).IsEqualTo(ChatSendOutcome.Accepted);
        await Assert.That(posts.Count).IsEqualTo(2);
        await Assert.That(posts[0].MessageId).IsNotNull();
        await Assert.That(posts[1].MessageId).IsEqualTo(posts[0].MessageId);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Two_unknown_outcomes_leave_the_send_unconfirmed_and_its_resend_keeps_the_id() => Run(async () => {
        using var rig = new GroupChatRig();
        Answer(rig, GroupChatCallKind.Unknown, GroupChatCallKind.Unknown, GroupChatCallKind.Ok);
        using var input = await Grouped(rig);

        await Assert.That(await input.SendAsync("go on", [], default)).IsEqualTo(ChatSendOutcome.Unconfirmed);
        await Assert.That(await input.SendAsync("go on", [], default)).IsEqualTo(ChatSendOutcome.Accepted);

        await Assert.That(Posts(rig).Select(p => p.MessageId).Distinct().Count()).IsEqualTo(1);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Two_sends_carry_two_ids() => Run(async () => {
        using var rig = new GroupChatRig();
        Answer(rig);
        using var input = await Grouped(rig);

        await input.SendAsync("go on", [], default);
        await input.SendAsync("go on", [], default);

        await Assert.That(Posts(rig).Select(p => p.MessageId).Distinct().Count()).IsEqualTo(2);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_refusal_is_rejected_with_its_sentence() => Run(async () => {
        using var rig = new GroupChatRig();
        Answer(rig, GroupChatCallKind.Refused);
        using var input = await Grouped(rig);

        await Assert.That(await input.SendAsync("go on", [], default)).IsEqualTo(ChatSendOutcome.Rejected);
        await Assert.That(input.Hint).IsEqualTo("This conversation is closed.");
    });

    /// A message of only whitespace and invisible characters, such as zero-width spaces, is an empty message: it is not
    /// sent, and the composer says so rather than reporting a refused request.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_invisible_message_reads_as_empty_and_is_not_sent() => Run(async () => {
        using var rig = new GroupChatRig();
        Answer(rig, GroupChatCallKind.Ok);
        using var input = await Grouped(rig);

        await Assert.That(await input.SendAsync("\u200b\u200b \u2060", [], default)).IsEqualTo(ChatSendOutcome.Rejected);
        await Assert.That(input.Hint).IsEqualTo(GroupChatCopy.EmptyMessage);
        await Assert.That(Posts(rig)).IsEmpty();
    });

    /// A rejected sign-in says to sign in again, not that this conversation refuses the viewer.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_send_while_signed_out_says_to_sign_in() => Run(async () => {
        using var rig = new GroupChatRig();
        Answer(rig, GroupChatCallKind.Unauthorized);
        using var input = await Grouped(rig);

        await Assert.That(await input.SendAsync("go on", [], default)).IsEqualTo(ChatSendOutcome.Rejected);
        await Assert.That(input.Hint).IsEqualTo(GroupChatInput.SignedOut);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_hidden_group_is_rejected() => Run(async () => {
        using var rig = new GroupChatRig();
        Answer(rig, GroupChatCallKind.NotFound);
        using var input = await Grouped(rig);

        await Assert.That(await input.SendAsync("go on", [], default)).IsEqualTo(ChatSendOutcome.Rejected);
        await Assert.That(input.Hint).IsEqualTo("You can't send to this conversation");

        await input.SendAsync("still there?", [], default);
        await Assert.That(rig.Lane.UserInputs.Select(u => u.Text)).IsEquivalentTo(["still there?"]);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_refusal_before_the_first_read_names_the_main_agent() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Epoch: 1));
        rig.Client.GetAsync(default!, default).ReturnsForAnyArgs(new TaskCompletionSource<GroupChatCall<GroupChatDetailDto>>().Task);
        rig.Client.PostAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(
            new GroupChatCall<GroupChatWriteResponseDto>(GroupChatCallKind.Refused, null, GroupChatRefusalCodes.ParticipantUnknown)));
        using var input = new GroupChatInput(Own(rig), rig.Session, rig.Client, HostedHarnessCatalog.LabelFor);
        rig.Connect();
        await Until(() => rig.Client.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.GetAsync)));

        await input.SendAsync("go on", [], default);

        await Assert.That(input.Hint).IsEqualTo("The main agent has left this conversation.");
    });

    /// A daemon-named refusal before the first read names the machine generically rather than leaving the name blank.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_refusal_before_the_first_read_names_the_agents_machine() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Epoch: 1));
        rig.Client.GetAsync(default!, default).ReturnsForAnyArgs(new TaskCompletionSource<GroupChatCall<GroupChatDetailDto>>().Task);
        rig.Client.PostAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(
            new GroupChatCall<GroupChatWriteResponseDto>(GroupChatCallKind.Refused, null, GroupChatRefusalCodes.DaemonOffline)));
        using var input = new GroupChatInput(Own(rig), rig.Session, rig.Client, HostedHarnessCatalog.LabelFor);
        rig.Connect();
        await Until(() => rig.Client.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.GetAsync)));

        await input.SendAsync("go on", [], default);

        await Assert.That(input.Hint).IsEqualTo("The agent's machine is offline. Continue once it reconnects.");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_refusal_from_a_group_naming_no_daemon_names_the_agents_machine() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Detail = DetailWith("host") with { DaemonName = "" };
        rig.Client.PostAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(
            new GroupChatCall<GroupChatWriteResponseDto>(GroupChatCallKind.Refused, null, GroupChatRefusalCodes.DaemonOffline)));
        using var input = await Grouped(rig);

        await input.SendAsync("go on", [], default);

        await Assert.That(input.Hint).IsEqualTo("The agent's machine is offline. Continue once it reconnects.");
    });

    /// When sends stop routing to the group, its notice goes with it, except the one saying the viewer can't send there.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(GroupChatCallKind.Refused, false)]
    [Arguments(GroupChatCallKind.Forbidden, true)]
    public Task A_group_notice_does_not_outlive_its_group(GroupChatCallKind answer, bool kept) => Run(async () => {
        using var rig = new GroupChatRig();
        Answer(rig, answer);
        var own = Own(rig);
        using var input = new GroupChatInput(own, rig.Session, rig.Client, HostedHarnessCatalog.LabelFor);
        await rig.ReadyAsync();
        await input.SendAsync("go on", [], default);
        var notice = input.Hint;
        string? routed = "g1";
        using var routes = rig.Session.SendsTo.Subscribe(id => routed = id);

        rig.DetailKind = GroupChatCallKind.NotFound;
        rig.Nudge();
        await Until(() => routed is null);

        await Assert.That(input.Hint).IsEqualTo(kept ? GroupChatInput.NotPermitted : own.Hint);
        await Assert.That(notice).IsNotEqualTo(own.Hint);
    });

    /// The host outlives its closed group, so its composer is its own again.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_closed_group_hands_the_composer_back_to_the_host() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Detail = DetailWith("host", GroupChatStates.Closed);
        var own = Own(rig);
        using var input = new GroupChatInput(own, rig.Session, rig.Client, HostedHarnessCatalog.LabelFor);
        await rig.ReadyAsync();

        await Assert.That(input.Availability).IsEqualTo(own.Availability);
        await Assert.That(input.Hint).IsEqualTo(own.Hint);
        await input.SendAsync("go on", [], default);

        await Assert.That(rig.Lane.UserInputs.Select(u => u.Text)).IsEquivalentTo(["go on"]);
        await rig.Client.DidNotReceiveWithAnyArgs().PostAsync(default!, default!, default);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Interrupt_cancels_the_running_turn() => Run(async () => {
        using var rig = new GroupChatRig();
        var running = Guid.NewGuid();
        rig.Detail = DetailWith("codex", GroupChatStates.Open,
            Turn(GroupChatStates.Running, kind: GroupChatTurnKinds.Introduce, participant: "codex"),
            Turn(GroupChatStates.Running, id: running));
        using var input = await Grouped(rig);

        await Assert.That(input.CanInterrupt).IsTrue();
        await input.InterruptAsync(default);

        await rig.Client.Received(1).CancelTurnAsync("g1", running, Arg.Any<CancellationToken>());
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_introduction_alone_is_not_interruptible() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Detail = DetailWith("host", GroupChatStates.Open, Turn(GroupChatStates.Running, kind: GroupChatTurnKinds.Introduce));
        using var input = await Grouped(rig);

        await Assert.That(input.CanInterrupt).IsFalse();
    });

    /// The group id alone routes a send: before the first detail read lands, or when reads keep failing, a send must not
    /// fall through to the host's own session.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(true)]
    [Arguments(false)]
    public Task A_send_before_the_group_is_read_goes_to_the_group(bool held) => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Epoch: 1));
        var never = new TaskCompletionSource<GroupChatCall<GroupChatDetailDto>>();
        if (held) rig.Client.GetAsync(default!, default).ReturnsForAnyArgs(never.Task);
        else rig.DetailKind = GroupChatCallKind.Unknown;
        Answer(rig);
        using var input = new GroupChatInput(Own(rig), rig.Session, rig.Client, HostedHarnessCatalog.LabelFor);
        rig.Connect();
        await Until(() => rig.Client.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.GetAsync)));

        var outcome = await input.SendAsync("go on", [], default);

        await Assert.That(outcome).IsEqualTo(ChatSendOutcome.Accepted);
        await Assert.That(rig.Lane.UserInputs).IsEmpty();
        await rig.Client.Received(1).PostAsync("g1", Arg.Is<PostGroupChatMessageRequestDto>(r => r.Text == "go on"), Arg.Any<CancellationToken>());
        await Assert.That(input.CanAttach).IsFalse();
        never.TrySetResult(new(GroupChatCallKind.NotFound));
    });

    /// The row's membership routes a send at once: a host never takes a group's message in its own session, whether the
    /// lane is down, the launch-feature read is out, or it went unanswered.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments("lane down")]
    [Arguments("read out")]
    [Arguments("read unanswered")]
    public Task A_listed_group_routes_before_the_server_says_it_offers_group_chat(string when) => Run(async () => {
        using var rig = new GroupChatRig();
        if (when == "read out") rig.Launch.GetLaunchFeaturesAsync(default).ReturnsForAnyArgs(new TaskCompletionSource<IReadOnlySet<string>?>().Task);
        if (when == "read unanswered") rig.Launch.GetLaunchFeaturesAsync(default).ReturnsForAnyArgs(Task.FromResult<IReadOnlySet<string>?>(null));
        rig.Client.GetAsync(default!, default).ReturnsForAnyArgs(new TaskCompletionSource<GroupChatCall<GroupChatDetailDto>>().Task);
        Answer(rig);
        using var input = new GroupChatInput(Own(rig), rig.Session, rig.Client, HostedHarnessCatalog.LabelFor);
        if (when != "lane down") rig.Connect();

        var outcome = await input.SendAsync("go on", [], default);

        await Assert.That(outcome).IsEqualTo(ChatSendOutcome.Accepted);
        await Assert.That(rig.Lane.UserInputs).IsEmpty();
        await rig.Client.Received(1).PostAsync("g1", Arg.Is<PostGroupChatMessageRequestDto>(r => r.Text == "go on"), Arg.Any<CancellationToken>());
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_group_the_viewer_may_not_read_routes_back_to_the_own_input() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Lane.StatusSubject.OnNext(new(ServerLaneState.Connected, Epoch: 1));
        rig.DetailKind = GroupChatCallKind.NotFound;
        using var input = new GroupChatInput(Own(rig), rig.Session, rig.Client, HostedHarnessCatalog.LabelFor);
        rig.Connect();
        await Until(() => rig.Client.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.GetAsync)));
        await Task.Delay(20);

        await input.SendAsync("go on", [], default);

        await Assert.That(rig.Lane.UserInputs.Select(u => u.Text)).IsEquivalentTo(["go on"]);
        await rig.Client.DidNotReceiveWithAnyArgs().PostAsync(default!, default!, default);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Without_a_group_every_member_delegates() => Run(async () => {
        using var rig = new GroupChatRig(listedGroup: null);
        rig.Connect();
        var own = Own(rig);
        using var input = new GroupChatInput(own, rig.Session, rig.Client, HostedHarnessCatalog.LabelFor);

        await Assert.That(input.CanAttach).IsEqualTo(own.CanAttach);
        await Assert.That(input.Hint).IsEqualTo(own.Hint);
        await Assert.That(input.Availability).IsEqualTo(own.Availability);
        await Assert.That(input.CanInterrupt).IsEqualTo(own.CanInterrupt);
        await input.SendAsync("go on", [], default);

        await Assert.That(rig.Lane.UserInputs.Select(u => u.Text)).IsEquivalentTo(["go on"]);
        await rig.Client.DidNotReceiveWithAnyArgs().PostAsync(default!, default!, default);
    });
}
