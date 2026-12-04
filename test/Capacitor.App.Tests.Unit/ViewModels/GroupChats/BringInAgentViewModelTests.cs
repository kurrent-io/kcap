using System.Collections.Frozen;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Cli.Core;
using Capacitor.Remote.Models;
using TUnit.Assertions.Enums;
using static Capacitor.App.Tests.Unit.ViewModels.GroupChats.GroupChatRig;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

/// A solo hosted session offers to bring in another agent, until one joins and the session is a group.
public class BringInAgentViewModelTests {
    static Task Run(Func<Task> body) => AvaloniaSession.WithImmediateRxScheduler(body);

    sealed class Card : IDisposable {
        public readonly GroupChatRig Rig;
        public readonly BehaviorSubject<bool> Offered = new(true);
        public readonly InviteChoicesViewModel Invite;
        public readonly ContinueWithViewModel ContinueWith;
        public readonly GroupParticipantsViewModel Participants;
        public readonly BringInAgentViewModel Vm;

        public Card(string? listedGroup) {
            Rig = new GroupChatRig(listedGroup);
            string[] vendors = ["claude", "codex", "gemini", "cursor", "opencode"];
            var catalog = Observable.Return<IReadOnlyDictionary<string, IReadOnlyList<ModelChoice>>>(FrozenDictionary<string, IReadOnlyList<ModelChoice>>.Empty);
            Invite = new InviteChoicesViewModel(Rig.Session, Rig.Client,
                Observable.Return<IReadOnlyList<DaemonInfo>>([new DaemonInfo { Name = "mac-mini", OwnerUserId = "me", Connected = true, SupportedVendors = vendors }]),
                Observable.Return<string?>("me"), catalog, new PlainSessionInvite("a1", Offered, Observable.Return("mac-mini")));
            ContinueWith = new ContinueWithViewModel("a1", Rig.Session, Rig.Client, Observable.Return<string[]?>(vendors),
                Observable.Return<string[]?>([DaemonCapabilities.SharedWorkspace]), Observable.Return("mac-mini"), catalog, () => "", () => { });
            Participants = new GroupParticipantsViewModel(Rig.Session, Rig.Client, HostedHarnessCatalog.LabelFor, Invite);
            Vm = new BringInAgentViewModel(Participants, Invite, ContinueWith);
        }

        public void Dispose() {
            Vm.Dispose();
            Participants.Dispose();
            ContinueWith.Dispose();
            Invite.Dispose();
            Rig.Dispose();
        }
    }

    /// Shown where Invite is offered on a session that is not a group, with at most three of the other harnesses.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_solo_session_offers_to_bring_in_another_agent() => Run(async () => {
        using var card = new Card(listedGroup: null);
        card.Rig.Connect();
        await Until(() => card.Vm.IsShown);

        var offered = card.Invite.Harnesses.Where(h => h.Available && h.Vendor != "claude").Select(h => h.Vendor).Take(3).ToList();
        await Assert.That(offered.Count).IsEqualTo(3);
        await Assert.That(card.Vm.Vendors).IsEquivalentTo(offered, CollectionOrdering.Matching);
        await Until(() => card.Vm.CanContinue);

        card.Offered.OnNext(false);
        await Until(() => !card.Vm.IsShown);
    });

    /// Once the session is a group the crew bar takes over and the card is gone.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_group_has_no_card() => Run(async () => {
        using var card = new Card(listedGroup: "g1");
        await card.Rig.ReadyAsync();
        await Until(() => card.Participants.IsGroup);

        await Assert.That(card.Vm.IsShown).IsFalse();
    });
}
