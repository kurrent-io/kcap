using System.Collections.Frozen;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.Composer;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Remote.Models;
using TUnit.Assertions.Enums;
using static Capacitor.App.Tests.Unit.ViewModels.GroupChats.GroupChatRig;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

/// An @ naming an agent that is not in the conversation offers to invite it, wherever Invite is offered.
public class GroupChatInputInviteTests {
    static ServerChatInput Own(GroupChatRig rig) => new("a1", rig.Lane, Observable.Return(SessionAccessState.Established),
        new BehaviorSubject<ChatSessionInfo>(new("Running", "Running", "claude", null, null, null, false, "", "s-host")), hasTerminal: true);

    static InviteChoicesViewModel Invite(GroupChatRig rig, IObservable<bool> offered) => new(rig.Session, rig.Client,
        Observable.Return<IReadOnlyList<DaemonInfo>>([new DaemonInfo {
            Name = "mac-mini", OwnerUserId = "me", Connected = true, SupportedVendors = ["claude", "codex", "gemini"],
        }]),
        Observable.Return<string?>("me"),
        Observable.Return<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>>(FrozenDictionary<string, IReadOnlyList<ModelChoice>>.Empty),
        new PlainSessionInvite("a1", offered, Observable.Return("mac-mini")));

    static IEnumerable<string> Rows(GroupChatInput input, string query) =>
        input.Participants.Rows(query, query.Length)!.Select(r => r switch {
            ParticipantMention p => $"ask {p.Display}",
            InviteMention i => $"invite {i.Display}",
            _ => r.ToString()!,
        });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_plain_session_offers_every_other_harness_while_invite_is() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var rig = new GroupChatRig(listedGroup: null);
        var offered = new BehaviorSubject<bool>(true);
        using var invite = Invite(rig, offered);
        using var input = new GroupChatInput(Own(rig), rig.Session, rig.Client, HostedHarnessCatalog.LabelFor, invite: invite);
        rig.Connect();
        await Until(() => invite.IsOffered);

        await Assert.That(Rows(input, "@")).IsEquivalentTo(["invite Codex", "invite Gemini"], CollectionOrdering.Matching);

        offered.OnNext(false);
        await Assert.That(Rows(input, "@")).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_group_offers_only_the_harnesses_not_in_it() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var rig = new GroupChatRig();
        using var invite = Invite(rig, Observable.Return(false));
        using var input = new GroupChatInput(Own(rig), rig.Session, rig.Client, HostedHarnessCatalog.LabelFor, invite: invite);
        await rig.ReadyAsync();
        await Until(() => invite.IsOffered);

        await Assert.That(Rows(input, "@")).IsEquivalentTo(["ask Codex", "invite Gemini"], CollectionOrdering.Matching);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Picking_an_uninvited_harness_asks_for_the_invite_panel() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var rig = new GroupChatRig(listedGroup: null);
        using var invite = Invite(rig, Observable.Return(true));
        using var input = new GroupChatInput(Own(rig), rig.Session, rig.Client, HostedHarnessCatalog.LabelFor, invite: invite);
        rig.Connect();
        await Until(() => invite.IsOffered);
        InviteMention? requested = null;
        input.InviteRequested += row => requested = row;
        using var picker = new ComposerPicker(Observable.Return<ComposerContext?>(null),
            new CommandCompletion(_ => Task.FromResult<IReadOnlyList<Capacitor.Cli.Core.HostedAgentCommand>>([]), _ => '/'),
            new MentionCompletion(_ => Task.FromResult<IReadOnlyList<string>>([]), (_, _) => Task.FromResult<IReadOnlyList<string>>([])),
            input.Participants, input.Pick);

        await picker.UpdateAsync("what changed? @cod", 18);
        var row = picker.Rows.OfType<InviteMention>().Single();
        var (text, caret) = ComposerPicker.Insert(row, "what changed? @cod", 18);
        picker.Picked(row, caret);

        await Assert.That(text).IsEqualTo("what changed? @Codex ");
        await Assert.That(requested?.Vendor).IsEqualTo("codex");
        await Assert.That(input.Recipient).IsNull();
    });

    /// A typed @ naming a harness Invite offers opens the Invite panel for it and sends nothing, leaving the text to ask it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_typed_name_of_an_uninvited_harness_opens_the_invite_panel_instead_of_sending() =>
        AvaloniaSession.WithImmediateRxScheduler(async () => {
            using var rig = new GroupChatRig(listedGroup: null);
            using var invite = Invite(rig, Observable.Return(true));
            using var input = new GroupChatInput(Own(rig), rig.Session, rig.Client, HostedHarnessCatalog.LabelFor, invite: invite);
            rig.Connect();
            await Until(() => invite.IsOffered);
            InviteMention? requested = null;
            input.InviteRequested += row => requested = row;

            await Assert.That(await input.SendAsync("@Codex dont read history, what changed?", [], default))
                .IsEqualTo(ChatSendOutcome.Rejected);

            await Assert.That(requested?.Vendor).IsEqualTo("codex");
            await Assert.That(GroupChatInputRecipientTests.Posts(rig)).IsEmpty();
        });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_typed_name_in_a_group_asks_a_guest_and_invites_only_the_uninvited() => AvaloniaSession.WithImmediateRxScheduler(async () => {
        using var rig = new GroupChatRig();
        using var invite = Invite(rig, Observable.Return(false));
        using var input = new GroupChatInput(Own(rig), rig.Session, rig.Client, HostedHarnessCatalog.LabelFor, invite: invite);
        await rig.ReadyAsync();
        await Until(() => invite.IsOffered);
        var requested = new List<string>();
        input.InviteRequested += row => requested.Add(row.Vendor);

        await input.SendAsync("@gemini have a look", [], default);
        await input.SendAsync("@codex have a look", [], default);
        await input.SendAsync("@Claude Code have a look", [], default);

        await Assert.That(requested).IsEquivalentTo(["gemini"]);
        await Assert.That(GroupChatInputRecipientTests.Posts(rig).Select(p => p.RecipientParticipantId))
            .IsEquivalentTo(["codex", null], CollectionOrdering.Matching);
    });
}
