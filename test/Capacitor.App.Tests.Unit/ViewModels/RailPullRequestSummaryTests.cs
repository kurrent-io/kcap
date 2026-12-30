using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.PullRequests;
using TUnit.Assertions.Enums;

namespace Capacitor.App.Tests.Unit.ViewModels;

public class RailPullRequestSummaryTests {
    static RailPullRequestMenuItem Item(int number, string lifecycle, string owner = "example", string repo = "repo") =>
        new(PullRequestWire.Subject(FakePullRequestSource.Link(number) with { Owner = owner, RepoName = repo }), null, lifecycle);

    /// Unfinished PRs lead, and within each group the highest number, the nearest thing to newest the listing has.
    [Test]
    public async Task Open_and_draft_prs_lead_and_the_highest_number_comes_first() {
        var summary = new RailPullRequestSummary([Item(3, "Merged"), Item(9, "Merged"), Item(5, "Open"), Item(7, "Unknown"), Item(4, "Draft")]);

        await Assert.That(summary.MenuItems.Select(i => i.Subject.Number)).IsEquivalentTo(new[] { 5, 4, 9, 7, 3 }, CollectionOrdering.Matching);
        await Assert.That(summary.MenuItems[0].NumberLabel).IsEqualTo("#5");
    }

    [Test]
    public async Task Prs_with_one_number_are_ordered_by_repository() {
        var summary = new RailPullRequestSummary([Item(5, "Open", "zeta"), Item(5, "Open", "acme", "web"), Item(5, "Open", "acme", "api")]);

        await Assert.That(summary.MenuItems.Select(i => i.Repository)).IsEquivalentTo(
            new[] { "acme/api", "acme/web", "zeta/repo" }, CollectionOrdering.Matching);
    }
}
