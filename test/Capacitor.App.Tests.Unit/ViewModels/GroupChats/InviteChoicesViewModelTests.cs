using System.Collections.Frozen;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;
using NSubstitute;
using TUnit.Assertions.Enums;
using static Capacitor.App.Tests.Unit.ViewModels.GroupChats.GroupChatRig;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

/// Invite brings a guest into an open group from the harnesses of the group's own daemon, read-only by the group's
/// rule, and says when that harness can only be asked to stay read-only.
public class InviteChoicesViewModelTests {
    sealed class Fixture : IDisposable {
        public readonly GroupChatRig Rig;
        public readonly BehaviorSubject<IReadOnlyList<DaemonInfo>> Daemons;
        public readonly InviteChoicesViewModel Vm;

        public readonly BehaviorSubject<bool> ContinueWithOffered = new(true);

        public Fixture(IReadOnlyList<DaemonInfo> daemons, bool plain = false, IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>? serverCatalog = null) {
            Rig = new GroupChatRig(plain ? null : "g1");
            Daemons = new(daemons);
            Vm = new InviteChoicesViewModel(Rig.Session, Rig.Client, Daemons, Observable.Return<string?>("me"),
                Observable.Return(serverCatalog ?? FrozenDictionary<string, IReadOnlyList<ModelChoice>>.Empty),
                plain ? new PlainSessionInvite("a1", ContinueWithOffered, Observable.Return("mac-mini")) : null);
        }

        public void Creates(GroupChatCallKind kind = GroupChatCallKind.Ok, string? code = null) =>
            Rig.Client.CreateAsync(default!, default).ReturnsForAnyArgs(Task.FromResult(new GroupChatCall<GroupChatWriteResponseDto>(
                kind, kind == GroupChatCallKind.Ok ? new() { GroupId = "g1", ParticipantId = "p2" } : null, code)));

        public void Invites(GroupChatCallKind kind = GroupChatCallKind.Ok, string? code = null) =>
            Rig.Client.InviteAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(new GroupChatCall<GroupChatWriteResponseDto>(
                kind, kind == GroupChatCallKind.Ok ? new() { GroupId = "g1", ParticipantId = "p3" } : null, code)));

        public List<InviteGroupChatParticipantRequestDto> Requests() => [.. Rig.Client.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.InviteAsync))
            .Select(c => c.GetArguments().OfType<InviteGroupChatParticipantRequestDto>().Single())];

        public void Dispose() {
            Vm.Dispose();
            Rig.Dispose();
        }
    }

    static DaemonInfo Daemon(string name = "mac-mini", string owner = "me", bool connected = true, string[]? vendors = null,
            Dictionary<string, string[]>? capabilities = null) => new() {
        Name = name, OwnerUserId = owner, Connected = connected, SupportedVendors = vendors ?? ["claude", "codex", "gemini"],
        HostedVendorCapabilities = capabilities,
    };

    static Task Run(Func<Fixture, Task> body, params DaemonInfo[] daemons) => Run(body, null, daemons);

    static Task Run(Func<Fixture, Task> body, IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>? serverCatalog, params DaemonInfo[] daemons) =>
        AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var fixture = new Fixture(daemons.Length == 0 ? [Daemon()] : daemons, serverCatalog: serverCatalog);
        await fixture.Rig.ReadyAsync();
        await Until(() => fixture.Vm.IsOffered);
        fixture.Vm.Opened();
        await body(fixture);
    });

    /// The pinned daemon's models are the ones its account can launch, so they win over the server's list for each vendor it
    /// lists; a vendor it lists nothing for keeps the server's.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_pinned_daemons_models_win_over_the_servers() => Run(async f => {
        await Until(() => f.Vm.ModelChoicesFor("codex").Count == 1);

        await Assert.That(f.Vm.ModelChoicesFor("codex").Select(m => m.Slug)).IsEquivalentTo(["gpt-6-astra"]);
        await Assert.That(f.Vm.ModelChoicesFor("claude").Select(m => m.Slug)).IsEquivalentTo(["opus"]);
    }, new Dictionary<string, IReadOnlyList<ModelChoice>> {
        ["codex"] = [new("gpt-6-astra-healthcare", "GPT-6 Astra Healthcare"), new("gpt-6-astra", "GPT-6 Astra")],
        ["claude"] = [new("opus", "Opus")],
    }, Daemon() with { VendorModels = new() { ["codex"] = [new() { Value = "gpt-6-astra", Label = "GPT-6 Astra" }] } });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Only_the_pinned_daemons_vendors_are_offered() => Run(async f => {
        await Assert.That(f.Vm.Harnesses.Where(h => h.Available).Select(h => h.Vendor))
            .IsEquivalentTo(["claude", "codex"], CollectionOrdering.Matching);
        var other = f.Vm.Harnesses.First(h => !h.Available);
        await Assert.That(f.Vm.UnavailableHarnessTip(other)).Contains("mac-mini");
        await Assert.That(f.Vm.AccountSection).IsFalse();
    }, Daemon(vendors: ["claude", "codex"]), Daemon(owner: "someone-else", vendors: ["gemini"]), Daemon(name: "other-box", vendors: ["grok"]));

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Invite_posts_the_chosen_harness_under_a_fresh_request_id() => Run(async f => {
        f.Invites();
        var completed = 0;
        f.Vm.Completed += () => completed++;
        await f.Vm.ChooseHarnessAsync("gemini");
        f.Vm.SelectedModel = "gemini-2.5-pro";

        await f.Vm.InviteCommand.Execute();
        await f.Vm.InviteCommand.Execute();

        var requests = f.Requests();
        await Assert.That(requests.Select(r => $"{r.Vendor}/{r.Model}")).IsEquivalentTo(
            ["gemini/gemini-2.5-pro", "gemini/gemini-2.5-pro"], CollectionOrdering.Matching);
        await Assert.That(requests[0].RequestId).IsNotNull();
        await Assert.That(requests[1].RequestId).IsNotEqualTo(requests[0].RequestId);
        await Assert.That(completed).IsEqualTo(2);
        await f.Rig.Client.DidNotReceiveWithAnyArgs().MakeMainAsync(default!, default!, default);
    });

    /// A retry after an unanswered invite repeats its request id, so the server does not bring in a second guest.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_retried_invite_reuses_its_request_id() => Run(async f => {
        f.Invites(GroupChatCallKind.Unknown);
        await f.Vm.ChooseHarnessAsync("codex");
        await f.Vm.InviteCommand.Execute();
        f.Invites();
        await f.Vm.InviteCommand.Execute();

        var requests = f.Requests();
        await Assert.That(requests[1].RequestId).IsEqualTo(requests[0].RequestId);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(true, false, null)]
    [Arguments(false, false, "Codex can't be held read-only on this machine. Its answers follow instructions only.")]
    [Arguments(false, true, "Codex can't be held read-only on this machine. Its answers follow instructions only.")]
    public Task The_note_names_an_unenforced_vendor(bool advertised, bool olderDaemon, string? expected) {
        Dictionary<string, string[]>? capabilities = olderDaemon ? null : new() {
            ["codex"] = advertised ? ["shared-workspace-resume/1", HostedVendorCapabilities.AskReadOnly] : ["shared-workspace-resume/1"],
        };
        return Run(async f => {
            await f.Vm.ChooseHarnessAsync("codex");

            await Assert.That(f.Vm.PostureNote).IsEqualTo(expected);
        }, Daemon(capabilities: capabilities));
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_offline_daemon_disables_invite() => Run(async f => {
        await Assert.That(f.Vm.CanInvite).IsTrue();
        await Assert.That(f.Vm.DisabledReason).IsNull();

        f.Daemons.OnNext([Daemon(connected: false)]);

        await Assert.That(f.Vm.CanInvite).IsFalse();
        await Assert.That(f.Vm.DisabledReason).IsEqualTo("mac-mini is offline. Invite once it reconnects.");
        await Assert.That(await f.Vm.InviteCommand.CanExecute.FirstAsync()).IsFalse();

        f.Daemons.OnNext([]);
        await Assert.That(f.Vm.CanInvite).IsFalse();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(GroupChatRefusalCodes.VendorNotAdvertised, "mac-mini doesn't offer Codex. Choose another agent.")]
    [Arguments(GroupChatRefusalCodes.DaemonOffline, "mac-mini is offline. Invite once it reconnects.")]
    [Arguments(GroupChatRefusalCodes.GroupClosed, "This conversation is closed.")]
    public Task A_refusal_reads_inline(string code, string expected) => Run(async f => {
        f.Invites(GroupChatCallKind.Refused, code);
        var completed = 0;
        f.Vm.Completed += () => completed++;
        await f.Vm.ChooseHarnessAsync("codex");

        await f.Vm.InviteCommand.Execute();

        await Assert.That(f.Vm.Refusal).IsEqualTo(expected);
        await Assert.That(completed).IsEqualTo(0);
        f.Vm.Opened();
        await Assert.That(f.Vm.Refusal).IsNull();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_closed_group_offers_no_invite() => Run(async f => {
        f.Rig.Detail = f.Rig.Detail with { State = GroupChatStates.Closed };
        f.Rig.Nudge();

        await Until(() => !f.Vm.IsOffered);
        await Assert.That(f.Vm.CanInvite).IsFalse();
    });

    static Task RunPlain(Func<Fixture, Task> body) => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var fixture = new Fixture([Daemon()], plain: true);
        fixture.Rig.Connect();
        await Until(() => fixture.Vm.IsOffered);
        fixture.Vm.Opened();
        await body(fixture);
    });

    /// A host outside a group offers Invite exactly where it offers Continue with.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_plain_session_offers_invite_where_continue_with_is_offered() => RunPlain(async f => {
        await Assert.That(f.Vm.CanInvite).IsTrue();

        f.ContinueWithOffered.OnNext(false);

        await Assert.That(f.Vm.IsOffered).IsFalse();
        await Assert.That(f.Vm.CanInvite).IsFalse();
    });

    /// The first invite creates the group around the host, which stays main, and follows it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_first_invite_creates_the_group_without_a_make_main() => RunPlain(async f => {
        f.Creates();
        var completed = 0;
        f.Vm.Completed += () => completed++;
        await f.Vm.ChooseHarnessAsync("codex");

        await f.Vm.InviteCommand.Execute();

        var create = f.Rig.Client.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.CreateAsync))
            .Select(c => c.GetArguments().OfType<CreateGroupChatRequestDto>().Single()).Single();
        await Assert.That((create.HostAgentId, create.Vendor)).IsEqualTo(("a1", "codex"));
        await Assert.That(f.Rig.Session.GroupId).IsEqualTo("g1");
        await Assert.That(completed).IsEqualTo(1);
        await f.Rig.Client.DidNotReceiveWithAnyArgs().InviteAsync(default!, default!, default);
        await f.Rig.Client.DidNotReceiveWithAnyArgs().MakeMainAsync(default!, default!, default);
    });

    /// Confirming an @ ask invites the harness, then posts the composer's text to the new guest; a retry after an
    /// unanswered post repeats its message id without inviting again, and only a delivered ask clears the composer.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Confirming_an_ask_invites_then_posts_one_ask() => RunPlain(async f => {
        f.Creates();
        var answers = new Queue<GroupChatCallKind>([GroupChatCallKind.Unknown, GroupChatCallKind.Ok]);
        f.Rig.Client.PostAsync(default!, default!, default).ReturnsForAnyArgs(_ =>
            Task.FromResult(new GroupChatCall<GroupChatWriteResponseDto>(answers.Dequeue(), new() { GroupId = "g1" })));
        var composer = "what changed? @Codex ";
        var completed = 0;
        f.Vm.Completed += () => completed++;

        f.Vm.PrepareAsk("codex", () => composer, sent => { if (composer == sent) composer = ""; });
        await Assert.That(f.Vm.SelectedVendor).IsEqualTo("codex");
        await f.Vm.InviteCommand.Execute();
        await Assert.That(composer).IsEqualTo("what changed? @Codex ");
        await f.Vm.InviteCommand.Execute();

        var posts = f.Rig.Client.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.PostAsync))
            .Select(c => c.GetArguments().OfType<PostGroupChatMessageRequestDto>().Single()).ToList();
        await Assert.That(posts.Select(p => $"{p.RecipientParticipantId}: {p.Text}")).IsEquivalentTo(
            ["p2: what changed? @Codex ", "p2: what changed? @Codex "], CollectionOrdering.Matching);
        await Assert.That(posts[1].MessageId).IsEqualTo(posts[0].MessageId);
        await f.Rig.Client.ReceivedWithAnyArgs(1).CreateAsync(default!, default);
        await f.Rig.Client.DidNotReceiveWithAnyArgs().MakeMainAsync(default!, default!, default);
        await Assert.That(composer).IsEmpty();
        await Assert.That(completed).IsEqualTo(1);
    });

    /// Closing the panel drops the ask: the text stays in the composer and a later Invite asks nothing.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_cancelled_ask_keeps_the_text() => RunPlain(async f => {
        f.Creates();
        var composer = "what changed? @Codex ";

        f.Vm.PrepareAsk("codex", () => composer, _ => composer = "");
        f.Vm.Closed();
        await f.Vm.InviteCommand.Execute();

        await f.Rig.Client.DidNotReceiveWithAnyArgs().PostAsync(default!, default!, default);
        await Assert.That(composer).IsEqualTo("what changed? @Codex ");
    });
}
