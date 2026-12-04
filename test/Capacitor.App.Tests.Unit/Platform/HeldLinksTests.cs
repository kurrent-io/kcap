using Capacitor.App.Platform;

namespace Capacitor.App.Tests.Unit.Platform;

public class HeldLinksTests {
    [Test]
    public async Task Links_raised_before_anyone_listens_reach_the_first_listener_in_order_once() {
        var links = new HeldLinks();
        var first = new List<string>();
        var second = new List<string>();

        links.Raise("a");
        links.Raise("b");
        links.Listen(first.Add);
        links.Listen(second.Add);

        await Assert.That(first).IsEquivalentTo(["a", "b"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(second).IsEmpty();
    }

    [Test]
    public async Task A_link_raised_to_a_listener_is_not_held_and_one_raised_after_it_left_waits_for_the_next() {
        var links = new HeldLinks();
        var left = new List<string>();
        var next = new List<string>();
        Action<string> leaving = left.Add;

        links.Listen(leaving);
        links.Raise("a");
        links.Ignore(leaving);
        links.Raise("b");
        links.Listen(next.Add);

        await Assert.That(left).IsEquivalentTo(["a"]);
        await Assert.That(next).IsEquivalentTo(["b"]);
    }

    [Test]
    public async Task Only_the_latest_links_are_held() {
        var links = new HeldLinks();
        var got = new List<string>();

        for (var i = 0; i < 20; i++) links.Raise($"l{i}");
        links.Listen(got.Add);

        await Assert.That(got.Count).IsEqualTo(16);
        await Assert.That(got[0]).IsEqualTo("l4");
        await Assert.That(got[^1]).IsEqualTo("l19");
    }
}
