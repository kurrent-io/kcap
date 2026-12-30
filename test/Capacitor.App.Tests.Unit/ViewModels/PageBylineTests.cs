using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.Http;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// Who the reader of a page is told it comes from, for each mix of owner, publisher and missing names.
public class PageBylineTests {
    static ArtefactDto Page(bool mine, string? owner) =>
        new("01ec", "Poll", "u1", "org", 3, DateTimeOffset.UnixEpoch, mine, null, null, "https://srv.test/pages/01ec") { OwnerName = owner };

    [Test]
    [Arguments(false, "Ada", "u1", "Ada", "Published by Ada")]
    [Arguments(true, "Ada", "u1", "Ada", "Published by you")]
    [Arguments(false, "Ada", "u2", "Brin", "Published by Brin · Owned by Ada")]
    [Arguments(true, "Ada", "u2", "Brin", "Published by Brin · Owned by you")]
    [Arguments(true, "Ada", "u2", "Ada", "Published by Ada · Owned by you")]
    [Arguments(false, "Ada", "u2", "Ada", "Published by Ada · Owned by Ada")]
    [Arguments(false, "Ada", "u2", null, "Published by someone in your org · Owned by Ada")]
    [Arguments(false, null, "u1", "Ada", "Published by Ada")]
    [Arguments(false, " ", "u1", null, "Published by someone in your org")]
    [Arguments(false, null, "u2", null, "Published by someone in your org · Owned by someone in your org")]
    public async Task The_byline_names_the_publisher_and_a_different_owner(bool mine, string? owner, string publishedBy, string? publisher, string expected) =>
        await Assert.That(PageByline.For(Page(mine, owner), new ArtefactVersionDto(3, publisher, publishedBy))).IsEqualTo(expected);

    [Test]
    public async Task An_unknown_publisher_is_not_taken_to_be_the_owner() {
        await Assert.That(PageByline.For(Page(false, "Ada"), null)).IsEqualTo("Owned by Ada");
        await Assert.That(PageByline.For(Page(true, null), new ArtefactVersionDto(3, null, null))).IsEqualTo("Owned by you");
    }

    [Test]
    [Arguments(false, "Ada", "Ada · ")]
    [Arguments(true, null, "You · ")]
    [Arguments(false, null, "")]
    public async Task A_listed_page_leads_with_its_owner_when_the_server_names_them(bool mine, string? owner, string lead) =>
        await Assert.That(PageRow.From(Page(mine, owner), DateTimeOffset.UnixEpoch.AddHours(3))!.Details).IsEqualTo($"{lead}Updated 3h ago");
}
