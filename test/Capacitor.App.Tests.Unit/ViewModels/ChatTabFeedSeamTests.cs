using System.Reactive.Linq;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core;
using Microsoft.Extensions.Time.Testing;
using static Capacitor.App.Tests.Unit.AvaloniaSession;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// The chat tab reads any paged feed the way it reads a remote session's: woken by the feed, paged on request.
public class ChatTabFeedSeamTests {
    static ChatSessionInfo Running(string key) => new("Running", "Running", "gemini", null, null, null, false, "", key);
    static ChatSessionInfo Ended(string key) => new("Ended", "Ended", "gemini", null, null, null, true, "", key);

    static ChatTabViewModel Chat(ChatSessionInfo session, Func<string, IChatTranscriptFeed> open, FakeTimeProvider time) =>
        new("a1", AgentOrigin.Remote, Observable.Return(session), Observable.Return<string[]?>(null), new AcceptingChatPromptInput(),
            new NoAttachmentUploader(), open, new RecordingOpener(), time, new FakePermissionService(), new SessionRuns(time));

    static ProjectedLine Text(long offset, string text) =>
        new(new ChatProjectionResult([new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: text)], [], []), offset);

    /// The poll clock never moves: only the feed's own signal can bring the row in.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_paged_feed_wakes_the_tab_on_change() => RunOnUiAsync(async () => {
        var time = new FakeTimeProvider();
        var feed = new FakePagedFeed();
        var chat = Chat(Running("g"), _ => feed, time);
        try {
            feed.Seed(false, Text(1, "first"));
            await WaitUntilAsync(() => chat.Items.OfType<AssistantTextItem>().Any(), what: "the seed");

            feed.Append(Text(2, "woken"));
            await WaitUntilAsync(() => chat.Items.OfType<AssistantTextItem>().Any(i => i.Text == "woken"), what: "the appended line");
        } finally { await chat.TeardownAsync(); }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_paged_feed_is_asked_for_older_lines_while_it_has_them() => RunOnUiAsync(async () => {
        var time = new FakeTimeProvider();
        var feed = new FakePagedFeed();
        var chat = Chat(Ended("g"), _ => feed, time);
        try {
            feed.Seed(true, Text(10, "newest"));
            await WaitUntilAsync(() => chat.Items.Count > 0, what: "the seed");
            var asked = feed.OlderRequests;

            await Assert.That(chat.RequestOlder()).IsTrue();
            await Assert.That(feed.OlderRequests).IsEqualTo(asked + 1);

            feed.PageOlder(false, Text(5, "older"));
            await WaitUntilAsync(() => chat.Items.OfType<AssistantTextItem>().FirstOrDefault()?.Text == "older", what: "the older page above");
            await Assert.That(chat.RequestOlder()).IsFalse();
        } finally { await chat.TeardownAsync(); }
    });

    /// A live session pages back to its start unasked unless its feed says not to; then only a scroll asks.
    [Test]
    [NotInParallel("AvaloniaSession")]
    [Arguments(true, 1)]
    [Arguments(false, 0)]
    public Task A_live_feed_pages_back_unasked_only_when_it_says_so(bool pagesBack, int unasked) => RunOnUiAsync(async () => {
        var time = new FakeTimeProvider();
        var feed = new FakePagedFeed { PagesBackWhileLive = pagesBack };
        var chat = Chat(Running("g"), _ => feed, time);
        try {
            feed.Seed(true, Text(10, "newest"));
            await WaitUntilAsync(() => chat.Items.Count > 0, what: "the seed");
            await Task.Delay(50);

            await Assert.That(feed.OlderRequests).IsEqualTo(unasked);
            await Assert.That(chat.RequestOlder()).IsTrue();
        } finally { await chat.TeardownAsync(); }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_feed_that_reads_off_the_ui_thread_is_read_there() => RunOnUiAsync(async () => {
        var time = new FakeTimeProvider();
        var feed = new FakePagedFeed { ReadsOffUiThread = true };
        var chat = Chat(Running("g"), _ => feed, time);
        try {
            feed.Seed(false, Text(1, "first"));
            await WaitUntilAsync(() => chat.Items.Count > 0, what: "the seed");
            feed.Append(Text(2, "next"));
            await WaitUntilAsync(() => chat.Items.OfType<AssistantTextItem>().Any(i => i.Text == "next"), what: "the appended line");

            await Assert.That(feed.ReadOnUiThread).IsFalse();
        } finally { await chat.TeardownAsync(); }
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_remote_feed_still_wakes_and_pages_through_the_seam() => RunOnUiAsync(async () => {
        using var access = new BehaviorSubject<SessionAccessState>(SessionAccessState.Established);
        var time = new FakeTimeProvider();
        var lane = new FakeServerLane();
        var server = new FakeSessionEvents([.. Enumerable.Range(0, 400).Select(static i =>
            RemoteFixtures.Event(i, CanonicalEventTypes.AssistantTextGenerated, $$"""{"content":"m{{i}}"}"""))]);
        RemoteTranscriptFeed? feed = null;
        var chat = Chat(Ended("s1"), key => feed = new RemoteTranscriptFeed(key, "gemini", access, server.Reader, lane, time, _ => { }, prefetch: 0), time);
        try {
            await WaitUntilAsync(() => chat.Items.Count > 0, what: "the seed");
            await WaitUntilAsync(() => lane.Tails.Count == 1, what: "the tail");
            lane.PushStreamEvent(RemoteFixtures.Envelope("s1", 400, CanonicalEventTypes.AssistantTextGenerated, """{"content":"live"}"""));
            await WaitUntilAsync(() => chat.Items.OfType<AssistantTextItem>().Any(i => i.Text == "live"), what: "the live line without a poll");

            await Assert.That(chat.RequestOlder()).IsTrue();
            await feed!.PendingOlderForTesting!;
            await WaitUntilAsync(() => (chat.Items[0] as AssistantTextItem)?.Text == "m0", what: "the older page");
            await Assert.That(chat.RequestOlder()).IsFalse();
        } finally { await chat.TeardownAsync(); }
    });
}
