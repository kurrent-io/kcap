using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.ViewModels;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// A grouped chat shows the local-lane cards of whichever agent is main, since the main's own rail row is hidden.
[NotInParallel(nameof(AvaloniaSession))]
public class PendingCardsFollowTests {
    [Test]
    public async Task A_local_card_follows_the_agent_id_stream() {
        await RunOnUiAsync(async () => {
            using var permissions = new FakePermissionService();
            var agentIds = new BehaviorSubject<string>("host");
            using var cards = new PendingCardsViewModel(agentIds, AgentOrigin.Local, Observable.Return<string?>("s1"), permissions, Observable.Return<string?>(null));
            permissions.Add(PermissionEntries.Entry("from-host", "host"));
            permissions.Add(PermissionEntries.Entry("from-codex", "codex"));

            await WaitUntilAsync(() => cards.PendingCards.Count == 1, what: "the host's card");
            await Assert.That(cards.PendingCards.Single().RequestId).IsEqualTo("from-host");

            agentIds.OnNext("codex");

            await WaitUntilAsync(() => cards.PendingCards is [{ RequestId: "from-codex" }], what: "only codex's card");
        });
    }

    [Test]
    public async Task A_fixed_agent_id_behaves_as_before() {
        await RunOnUiAsync(async () => {
            using var permissions = new FakePermissionService();
            using var cards = new PendingCardsViewModel("host", AgentOrigin.Local, Observable.Return<string?>("s1"), permissions, Observable.Return<string?>(null));
            permissions.Add(PermissionEntries.Entry("from-host", "host"));
            permissions.Add(PermissionEntries.Entry("from-codex", "codex"));

            await WaitUntilAsync(() => cards.PendingCards.Count == 1, what: "the host's card");
            await Assert.That(cards.PendingCards.Single().RequestId).IsEqualTo("from-host");
        });
    }
}
