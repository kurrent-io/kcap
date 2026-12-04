using System.Collections.Frozen;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using Capacitor.App.Services;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Cli.Core;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;
using NSubstitute;
using TUnit.Assertions.Enums;
using static Capacitor.App.Tests.Unit.ViewModels.GroupChats.GroupChatRig;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

/// "Continue with" starts or joins the host's group on its pinned daemon, makes the chosen agent main, then posts the
/// composer's text to the group itself.
public class ContinueWithViewModelTests {
    sealed class Fixture : IDisposable {
        public readonly GroupChatRig Rig;
        public readonly BehaviorSubject<string[]?> Vendors = new(["claude", "codex"]);
        public readonly BehaviorSubject<string[]?> Capabilities = new([DaemonCapabilities.SharedWorkspace]);
        public string Composer = "";
        public int Cleared;
        public readonly ContinueWithViewModel Vm;

        public Fixture(string? listedGroup = null) {
            Rig = new GroupChatRig(listedGroup);
            Vm = new ContinueWithViewModel("a1", Rig.Session, Rig.Client, Vendors, Capabilities, Observable.Return("mac-mini"),
                Observable.Return<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>>(FrozenDictionary<string, IReadOnlyList<ModelChoice>>.Empty),
                () => Composer, () => { Cleared++; Composer = ""; }, Rig.Time);
        }

        public void Creates(GroupChatCallKind kind = GroupChatCallKind.Ok, string? code = null, string participant = "p2", string groupId = "g1") =>
            Rig.Client.CreateAsync(default!, default).ReturnsForAnyArgs(Task.FromResult(new GroupChatCall<GroupChatWriteResponseDto>(
                kind, kind == GroupChatCallKind.Ok ? new() { GroupId = groupId, ParticipantId = participant } : null, code)));

        public List<T> Requests<T>(string method) =>
            [.. Rig.Client.ReceivedCalls().Where(c => c.GetMethodInfo().Name == method).Select(c => c.GetArguments().OfType<T>().Single())];

        public List<string> Calls() => [.. Rig.Client.ReceivedCalls().Select(c => c.GetMethodInfo().Name)
            .Where(n => n is not (nameof(IGroupChatClient.GetAsync) or nameof(IGroupChatClient.EntriesAsync)))];

        public void Dispose() {
            Vm.Dispose();
            Rig.Dispose();
        }
    }

    static Task Run(Func<Fixture, Task> body, string? listedGroup = null) => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var fixture = new Fixture(listedGroup);
        fixture.Rig.Connect();
        await Until(() => fixture.Vm.IsOffered || !fixture.Rig.Offered);
        fixture.Vm.Opened();
        await body(fixture);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Without_the_server_feature_nothing_is_offered() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var fixture = new Fixture();
        fixture.Rig.Offered = false;
        fixture.Rig.Connect();
        await Task.Delay(50);

        await Assert.That(fixture.Vm.IsOffered).IsFalse();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_ended_or_unowned_host_is_not_offered() => Run(async f => {
        await Assert.That(f.Vm.IsOffered).IsTrue();
        f.Rig.Row.OnNext(HostRow(null) with { OwnerIsViewer = false });
        await Assert.That(f.Vm.IsOffered).IsFalse();
        f.Rig.Row.OnNext(HostRow(null) with { Status = "Completed" });
        await Assert.That(f.Vm.IsOffered).IsFalse();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Harnesses_are_the_pinned_daemons_vendors() => Run(async f => {
        await Assert.That(f.Vm.Harnesses.Where(h => h.Available).Select(h => h.Vendor)).IsEquivalentTo(["claude", "codex"], CollectionOrdering.Matching);
        var other = f.Vm.Harnesses.First(h => !h.Available);
        await Assert.That(f.Vm.UnavailableHarnessTip(other)).IsNotNull();
        await Assert.That(f.Vm.UnavailableHarnessTip(f.Vm.Harnesses.First(h => h.Vendor == "codex"))).IsNull();
        await Assert.That(f.Vm.AccountSection).IsFalse();
    });

    /// From a solo session the chosen agent takes over: it is made main, and the agent the session started with leaves,
    /// which ends its session.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Continue_creates_makes_main_then_the_former_host_leaves() => Run(async f => {
        f.Creates();
        await f.Vm.ChooseHarnessAsync("codex");

        await f.Vm.ContinueCommand.Execute();

        await Assert.That(f.Calls()).IsEquivalentTo([nameof(IGroupChatClient.CreateAsync), nameof(IGroupChatClient.MakeMainAsync),
            nameof(IGroupChatClient.LeaveAsync)], CollectionOrdering.Matching);
        await f.Rig.Client.Received(1).LeaveAsync("g1", "host", Arg.Any<CancellationToken>());
        var create = f.Requests<CreateGroupChatRequestDto>(nameof(IGroupChatClient.CreateAsync)).Single();
        await Assert.That((create.HostAgentId, create.Vendor)).IsEqualTo(("a1", "codex"));
        await Assert.That(f.Rig.Session.GroupId).IsEqualTo("g1");
        await Assert.That(f.Vm.Refusal).IsNull();
    });

    /// Runs an attempt while advancing the clock, so the leave's waits pass.
    static async Task ContinueAdvancing(Fixture f) {
        var running = f.Vm.ContinueCommand.Execute().ToTask();
        for (var i = 0; i < 200 && !running.IsCompleted; i++) {
            await Task.Delay(5);
            f.Rig.Time.Advance(TimeSpan.FromSeconds(1));
        }
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// The host leaves only once the new main's agent runs: a main still launching is waited for.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_host_leaves_once_the_new_main_runs() => Run(async f => {
        f.Creates(participant: "codex");
        var launching = DetailWith("codex") with {
            Participants = [.. DetailWith("codex").Participants.Select(p => p.IsMain ? p with { State = GroupChatStates.Launching } : p)],
        };
        f.Rig.Detail = launching;
        await f.Vm.ChooseHarnessAsync("codex");

        var running = f.Vm.ContinueCommand.Execute().ToTask();
        await Task.Delay(50);
        await f.Rig.Client.DidNotReceiveWithAnyArgs().LeaveAsync(default!, default!, default);

        f.Rig.Detail = DetailWith("codex");
        for (var i = 0; i < 200 && !running.IsCompleted; i++) {
            await Task.Delay(5);
            f.Rig.Time.Advance(TimeSpan.FromSeconds(1));
        }
        await running.WaitAsync(TimeSpan.FromSeconds(10));

        await f.Rig.Client.Received(1).LeaveAsync("g1", "host", Arg.Any<CancellationToken>());
        await Assert.That(f.Vm.Refusal).IsNull();
    });

    /// The server's "main not ready" is retried with a bounded backoff; past it the host stays and the attempt says why.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(2, true)]
    [Arguments(1000, false)]
    public Task Main_not_ready_is_retried_then_given_up(int refusals, bool leaves) => Run(async f => {
        f.Creates(participant: "codex");
        f.Rig.Detail = DetailWith("codex");
        var answered = 0;
        f.Rig.Client.LeaveAsync(default!, default!, default).ReturnsForAnyArgs(_ => Task.FromResult(++answered <= refusals
            ? new GroupChatCall<GroupChatWriteResponseDto>(GroupChatCallKind.Refused, null, GroupChatRefusalCodes.MainNotReady)
            : Written()));
        await f.Vm.ChooseHarnessAsync("codex");

        await ContinueAdvancing(f);

        await Assert.That(answered).IsEqualTo(leaves ? refusals + 1 : ContinueWithViewModel.LeaveBackoff.Length + 1);
        await Assert.That(f.Vm.Refusal is null).IsEqualTo(leaves);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Continue_in_a_group_invites_instead() => Run(async f => {
        await f.Rig.ReadyAsync();
        f.Rig.Client.InviteAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Written("p3")));
        await f.Vm.ChooseHarnessAsync("codex");

        await f.Vm.ContinueCommand.Execute();

        await Assert.That(f.Calls()).IsEquivalentTo([nameof(IGroupChatClient.InviteAsync), nameof(IGroupChatClient.MakeMainAsync)], CollectionOrdering.Matching);
        await f.Rig.Client.Received(1).MakeMainAsync("g1", "p3", Arg.Any<CancellationToken>());
        await f.Rig.Client.DidNotReceiveWithAnyArgs().LeaveAsync(default!, default!, default);
    }, listedGroup: "g1");

    /// A closed group leaves the host on its own: Continue with starts a new group rather than inviting into the closed one.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_closed_group_offers_a_new_one() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var f = new Fixture(listedGroup: "g1");
        f.Rig.Detail = DetailWith("codex", GroupChatStates.Closed);
        await f.Rig.ReadyAsync();
        await Until(() => f.Vm.IsOffered);
        await Assert.That(f.Vm.Participants).IsEmpty();
        f.Rig.Detail = DetailWith("codex") with { GroupId = "g2" };
        f.Creates(groupId: "g2");
        await f.Vm.ChooseHarnessAsync("codex");

        await f.Vm.ContinueCommand.Execute();

        await Assert.That(f.Calls()).IsEquivalentTo([nameof(IGroupChatClient.CreateAsync), nameof(IGroupChatClient.MakeMainAsync),
            nameof(IGroupChatClient.LeaveAsync)], CollectionOrdering.Matching);
        await Assert.That(f.Rig.Session.GroupId).IsEqualTo("g2");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_daemon_listed_without_a_shared_worktree_is_not_offered() => Run(async f => {
        f.Capabilities.OnNext(["context-seed/1"]);

        await Assert.That(f.Vm.IsOffered).IsFalse();
        await Assert.That(f.Vm.CanContinue).IsFalse();
        await Assert.That(f.Vm.Refusal).IsNull();
        await f.Vm.ContinueCommand.Execute().Catch(Observable.Return(System.Reactive.Unit.Default));
        await f.Rig.Client.DidNotReceiveWithAnyArgs().CreateAsync(default!, default);
    });

    /// Text typed while the post is out is a new draft: only the text that went out is cleared.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_edit_typed_while_the_post_is_out_stays_in_the_composer() => Run(async f => {
        f.Creates();
        f.Composer = "go on";
        f.Rig.Client.PostAsync(default!, default!, default).ReturnsForAnyArgs(_ => {
            f.Composer = "go on, and then";
            return Task.FromResult(Written());
        });

        await f.Vm.ContinueCommand.Execute();

        await Assert.That(f.Cleared).IsEqualTo(0);
        await Assert.That(f.Composer).IsEqualTo("go on, and then");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_daemon_without_a_shared_worktree_refuses_with_a_reason() => Run(async f => {
        f.Creates(GroupChatCallKind.Refused, GroupChatRefusalCodes.SharedWorkspaceUnsupported);

        await f.Vm.ContinueCommand.Execute();

        await Assert.That(f.Vm.Refusal).IsEqualTo(
            "mac-mini can't share this session's worktree with another agent. Update kcap on mac-mini, then try again.");
        await f.Rig.Client.DidNotReceiveWithAnyArgs().MakeMainAsync(default!, default!, default);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Composer_text_goes_out_after_the_switch() => Run(async f => {
        f.Creates();
        f.Composer = "go on";
        f.Vm.Opened();
        await Assert.That(f.Vm.ContinueLabel).IsEqualTo("Continue and send");

        await f.Vm.ContinueCommand.Execute();

        await Assert.That(f.Calls()).IsEquivalentTo([nameof(IGroupChatClient.CreateAsync), nameof(IGroupChatClient.MakeMainAsync),
            nameof(IGroupChatClient.PostAsync), nameof(IGroupChatClient.LeaveAsync)], CollectionOrdering.Matching);
        await f.Rig.Client.Received(1).PostAsync("g1", Arg.Is<PostGroupChatMessageRequestDto>(r => r.Text == "go on" && r.MessageId != null),
            Arg.Any<CancellationToken>());
        await Assert.That(f.Cleared).IsEqualTo(1);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Composer_text_sent_before_the_detail_arrives_reaches_the_group() => Run(async f => {
        var held = new TaskCompletionSource<GroupChatCall<GroupChatDetailDto>>();
        f.Rig.Client.GetAsync(default!, default).ReturnsForAnyArgs(held.Task);
        f.Creates();
        f.Composer = "go on";
        f.Vm.Opened();

        // The post goes out before any read of the group; only the host's leave, after it, reads the detail.
        var running = f.Vm.ContinueCommand.Execute().ToTask();
        await Until(() => f.Rig.Client.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.PostAsync)));

        await f.Rig.Client.Received(1).PostAsync("g1", Arg.Is<PostGroupChatMessageRequestDto>(r => r.Text == "go on"), Arg.Any<CancellationToken>());
        await Assert.That(f.Rig.Lane.UserInputs).IsEmpty();
        held.SetResult(new(GroupChatCallKind.NotFound));
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Continue_makes_main_the_participant_the_create_returned() => Run(async f => {
        f.Creates(participant: "p2");

        await f.Vm.ContinueCommand.Execute();

        await f.Rig.Client.Received(1).MakeMainAsync("g1", "p2", Arg.Any<CancellationToken>());
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_refused_post_keeps_the_composer_text() => Run(async f => {
        f.Creates();
        f.Rig.Client.PostAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(
            new GroupChatCall<GroupChatWriteResponseDto>(GroupChatCallKind.Refused, null, GroupChatRefusalCodes.GroupClosed)));
        f.Composer = "go on";
        f.Vm.Opened();

        await f.Vm.ContinueCommand.Execute();

        await Assert.That(f.Composer).IsEqualTo("go on");
        await Assert.That(f.Cleared).IsEqualTo(0);
        await Assert.That(f.Vm.Refusal).IsEqualTo("This conversation is closed.");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Switching_back_is_make_main_only() => Run(async f => {
        f.Rig.Detail = DetailWith("codex");
        f.Rig.Nudge();
        await Until(() => f.Vm.Participants is [{ ParticipantId: "host" }]);
        var host = f.Vm.Participants.Single();
        await Assert.That(host.AccessibleName).IsEqualTo("Make Claude Code the main agent");

        await f.Vm.SwitchToCommand.Execute(host);

        await Assert.That(f.Calls()).IsEquivalentTo([nameof(IGroupChatClient.MakeMainAsync)]);
        await f.Rig.Client.Received(1).MakeMainAsync("g1", "host", Arg.Any<CancellationToken>());
    }, listedGroup: "g1");

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_retried_continue_reuses_its_request_id() => Run(async f => {
        f.Creates(GroupChatCallKind.Unknown);
        await f.Vm.ContinueCommand.Execute();
        await Assert.That(f.Vm.Refusal).IsNotNull();
        f.Creates();
        await f.Vm.ContinueCommand.Execute();

        var ids = f.Requests<CreateGroupChatRequestDto>(nameof(IGroupChatClient.CreateAsync)).Select(r => r.RequestId).ToList();
        await Assert.That(ids.Count).IsEqualTo(2);
        await Assert.That(ids[1]).IsEqualTo(ids[0]);

        f.Vm.Opened();
        await Assert.That(f.Vm.Refusal).IsNull();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Reopening_after_a_failed_switch_reuses_the_ids_and_invites_no_second_guest() => Run(async f => {
        f.Creates();
        f.Rig.Client.MakeMainAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(
            new GroupChatCall<GroupChatWriteResponseDto>(GroupChatCallKind.Refused, null, GroupChatRefusalCodes.DaemonOffline)));
        f.Composer = "go on";
        f.Vm.Opened();
        await f.Vm.ContinueCommand.Execute();
        await Assert.That(f.Vm.Refusal).IsNotNull();

        f.Rig.Client.MakeMainAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Written()));
        f.Rig.Client.PostAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(
            new GroupChatCall<GroupChatWriteResponseDto>(GroupChatCallKind.Unknown)));
        f.Vm.Opened();
        await f.Vm.ContinueCommand.Execute();
        f.Rig.Client.PostAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Written()));
        f.Vm.Opened();
        await f.Vm.ContinueCommand.Execute();

        await Assert.That(f.Calls().Count(c => c is nameof(IGroupChatClient.CreateAsync) or nameof(IGroupChatClient.InviteAsync))).IsEqualTo(1);
        var posts = f.Requests<PostGroupChatMessageRequestDto>(nameof(IGroupChatClient.PostAsync));
        await Assert.That(posts.Count).IsEqualTo(2);
        await Assert.That(posts[1].MessageId).IsEqualTo(posts[0].MessageId);
        await Assert.That(f.Cleared).IsEqualTo(1);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Picking_another_harness_after_a_failure_brings_in_a_new_guest() => Run(async f => {
        f.Vendors.OnNext(["claude", "codex", "gemini"]);
        f.Creates(participant: "p2");
        f.Rig.Client.MakeMainAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(
            new GroupChatCall<GroupChatWriteResponseDto>(GroupChatCallKind.Refused, null, GroupChatRefusalCodes.DaemonOffline)));
        await f.Vm.ContinueCommand.Execute();

        f.Rig.Client.MakeMainAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Written()));
        f.Rig.Client.InviteAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Written("p3")));
        f.Vm.Opened();
        await f.Vm.ChooseHarnessAsync("gemini");
        await f.Vm.ContinueCommand.Execute();

        var created = f.Requests<CreateGroupChatRequestDto>(nameof(IGroupChatClient.CreateAsync)).Single();
        var invited = f.Requests<InviteGroupChatParticipantRequestDto>(nameof(IGroupChatClient.InviteAsync)).Single();
        await Assert.That(invited.Vendor).IsEqualTo("gemini");
        await Assert.That(invited.RequestId).IsNotEqualTo(created.RequestId);
        await f.Rig.Client.Received(1).MakeMainAsync("g1", "p3", Arg.Any<CancellationToken>());
        await f.Rig.Client.Received(1).MakeMainAsync("g1", "p2", Arg.Any<CancellationToken>());
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Edited_text_after_an_unconfirmed_post_goes_out_under_a_new_id() => Run(async f => {
        f.Creates();
        f.Rig.Client.PostAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(
            new GroupChatCall<GroupChatWriteResponseDto>(GroupChatCallKind.Unknown)));
        f.Composer = "go on";
        f.Vm.Opened();
        await f.Vm.ContinueCommand.Execute();

        f.Rig.Client.PostAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Written()));
        f.Composer = "go on, carefully";
        f.Vm.Opened();
        await f.Vm.ContinueCommand.Execute();

        var posts = f.Requests<PostGroupChatMessageRequestDto>(nameof(IGroupChatClient.PostAsync));
        await Assert.That(posts.Select(p => p.Text ?? "")).IsEquivalentTo(["go on", "go on, carefully"], CollectionOrdering.Matching);
        await Assert.That(posts[1].MessageId).IsNotEqualTo(posts[0].MessageId);
        await Assert.That(f.Calls().Count(c => c == nameof(IGroupChatClient.CreateAsync))).IsEqualTo(1);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_finished_continue_closes_and_the_next_one_starts_fresh() => Run(async f => {
        f.Creates();
        var completed = 0;
        f.Vm.Completed += () => completed++;
        await f.Vm.ContinueCommand.Execute();
        await Assert.That(completed).IsEqualTo(1);

        f.Rig.Client.InviteAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Written("p3")));
        f.Vm.Opened();
        await f.Vm.ContinueCommand.Execute();

        var first = f.Requests<CreateGroupChatRequestDto>(nameof(IGroupChatClient.CreateAsync)).Single().RequestId;
        var second = f.Requests<InviteGroupChatParticipantRequestDto>(nameof(IGroupChatClient.InviteAsync)).Single().RequestId;
        await Assert.That(second).IsNotEqualTo(first);
        await Assert.That(completed).IsEqualTo(2);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Already_main_counts_as_done() => Run(async f => {
        f.Creates();
        f.Rig.Client.MakeMainAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(
            new GroupChatCall<GroupChatWriteResponseDto>(GroupChatCallKind.Refused, null, GroupChatRefusalCodes.AlreadyMain)));
        f.Composer = "go on";
        f.Vm.Opened();

        await f.Vm.ContinueCommand.Execute();

        await Assert.That(f.Vm.Refusal).IsNull();
        await Assert.That(f.Cleared).IsEqualTo(1);
    });
}
