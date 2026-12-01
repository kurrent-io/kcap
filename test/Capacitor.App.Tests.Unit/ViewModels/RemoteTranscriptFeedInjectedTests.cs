using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.Remote.Models;
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.RemoteFixtures;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// A feed told to skip injected history drops those events before projection, in the seed, the tail and older pages.
public class RemoteTranscriptFeedInjectedTests {
    const string Grant = "0123456789abcdef0123456789abcdef";

    static SessionEventDto Text(long number, string text, bool injected = false) =>
        Event(number, CanonicalEventTypes.AssistantTextGenerated, $$"""{"content":"{{text}}"}""") with { IsInjectedHistory = injected };

    static (RemoteTranscriptFeed Feed, FakeServerLane Lane) Open(FakeSessionEvents server, bool skip, int window = RemoteTranscriptFeed.Window) {
        var lane = new FakeServerLane();
        var access = new BehaviorSubject<SessionAccessState>(SessionAccessState.Established);
        return (new RemoteTranscriptFeed("s1", "gemini", access, server.Reader, lane, new FakeTimeProvider(), _ => { },
            window: window, prefetch: 0, skipInjectedHistory: skip), lane);
    }

    static string[] Texts(FeedRead read) => [.. read.Lines.Select(l => l.Projection.Envelopes[0].Text ?? "")];

    [Test]
    public async Task Injected_history_is_dropped_before_projection() {
        var (feed, lane) = Open(new FakeSessionEvents(Text(0, "old a", injected: true), Text(1, "old b", injected: true), Text(2, "mine")), skip: true);
        using var _ = feed;
        await WaitUntilAsync(() => lane.Tails.Count == 1, what: "the tail");

        await Assert.That(Texts(feed.ReadAppended())).IsEquivalentTo(new[] { "mine" });

        lane.PushStreamEvent(Envelope("s1", 3, CanonicalEventTypes.AssistantTextGenerated, """{"content":"live injected"}""") with {
            JsonMetadata = $$"""{"$injectedHistory":"{{Grant}}"}""",
        });
        lane.PushStreamEvent(Envelope("s1", 4, CanonicalEventTypes.AssistantTextGenerated, """{"content":"live"}"""));
        await WaitUntilAsync(() => feed.CurrentOffset == 5, what: "the live events");
        await Assert.That(Texts(feed.ReadAppended())).IsEquivalentTo(new[] { "live" });
    }

    [Test]
    public async Task An_older_page_drops_injected_history_too() {
        var (feed, lane) = Open(new FakeSessionEvents(Text(0, "old a", injected: true), Text(1, "old b"), Text(2, "mine")), skip: true, window: 1);
        using var _ = feed;
        await WaitUntilAsync(() => lane.Tails.Count == 1, what: "the tail");
        feed.ReadAppended();

        await Assert.That(feed.RequestOlder()).IsTrue();
        await feed.PendingOlderForTesting!;
        await Assert.That(feed.ReadAppended().Older.Select(l => l.Projection.Envelopes[0].Text ?? "")).IsEquivalentTo(new[] { "old b" });
        await Assert.That(feed.RequestOlder()).IsTrue();
        await feed.PendingOlderForTesting!;
        await Assert.That(feed.ReadAppended().Older).IsEmpty();
    }

    [Test]
    public async Task A_feed_without_the_flag_keeps_them() {
        var (feed, lane) = Open(new FakeSessionEvents(Text(0, "old a", injected: true), Text(1, "old b", injected: true), Text(2, "mine")), skip: false);
        using var _ = feed;
        await WaitUntilAsync(() => lane.Tails.Count == 1, what: "the tail");

        await Assert.That(Texts(feed.ReadAppended())).IsEquivalentTo(new[] { "old a", "old b", "mine" });
    }
}
