using System.Reactive.Subjects;
using System.Text.Json;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.Cli.Core;
using Capacitor.Remote.Models;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// A remote subagent's events are paged in order, polled while it runs, and fetched no more once it
/// has ended and its last page is in.
public class RemoteSubagentFeedTests {
    static SessionEventDto Text(long number, string text) => new() {
        EventType   = "AssistantTextGenerated",
        EventNumber = number,
        Payload     = JsonElement.Parse($$"""{"content":"{{text}}"}"""),
    };

    sealed class Server {
        public readonly List<SessionEventDto> Events = [];
        public readonly List<long> Requests = [];
        public int PageSize = 100;
        public bool Missing;
        public bool Unauthorized;
        public int? FailRequest;
        public Action? OnRead;

        public Task<StreamEventsFetch> Read(string sessionId, string agentId, long from, CancellationToken ct) {
            Requests.Add(from);
            OnRead?.Invoke();
            if (FailRequest == Requests.Count) return Task.FromResult(new StreamEventsFetch(null));
            if (Missing) return Task.FromResult(new StreamEventsFetch(null, NotFound: true));
            if (Unauthorized) return Task.FromResult(new StreamEventsFetch(null, Unauthorized: true));
            // As the server pages: `from` counts events already received, from the oldest one still kept.
            var page = Events.Skip((int)from).Take(PageSize).ToArray();
            int? next = from + page.Length < Events.Count ? (int)from + page.Length : null;
            return Task.FromResult(new StreamEventsFetch(new StreamEventsPage { Events = page, NextFrom = next, LastEventNumber = Events.Count == 0 ? -1 : Events[^1].EventNumber }));
        }
    }

    static string Texts(FeedRead read) => string.Join(",", read.Lines.SelectMany(l => l.Projection.Envelopes).Select(e => e.Text));

    [Test]
    public async Task A_running_subagent_is_paged_then_polled_and_an_ended_one_stops_once_complete() {
        var server = new Server { PageSize = 2 };
        server.Events.AddRange([Text(0, "a"), Text(1, "b"), Text(2, "c")]);
        var clock = new FakeTimeProvider();
        var running = true;
        using var feed = new RemoteSubagentFeed("s1", "a1", "claude", server.Read, () => running, clock, _ => { });

        await Assert.That(Texts(feed.ReadAppended())).IsEqualTo("a,b,c");
        await Assert.That(feed.CurrentOffset).IsEqualTo(2);

        server.Events.Add(Text(3, "d"));
        await Assert.That(feed.ReadAppended().Lines).IsEmpty();
        clock.Advance(RemoteSubagentFeed.PollInterval);
        await Assert.That(Texts(feed.ReadAppended())).IsEqualTo("d");

        running = false;
        server.Events.Add(Text(4, "e"));
        clock.Advance(RemoteSubagentFeed.PollInterval);
        await Assert.That(Texts(feed.ReadAppended())).IsEqualTo("e");

        // Its last events can land after the parent hears it ended, so one more read follows.
        server.Events.Add(Text(5, "f"));
        clock.Advance(RemoteSubagentFeed.PollInterval);
        await Assert.That(Texts(feed.ReadAppended())).IsEqualTo("f");

        var requests = server.Requests.Count;
        clock.Advance(RemoteSubagentFeed.PollInterval);
        await Assert.That(feed.ReadAppended().Lines).IsEmpty();
        await Assert.That(server.Requests.Count).IsEqualTo(requests);

        // Nothing bounds how long its last events trail its end, so it still looks now and then.
        server.Events.Add(Text(6, "g"));
        clock.Advance(RemoteSubagentFeed.EndedPollInterval);
        await Assert.That(Texts(feed.ReadAppended())).IsEqualTo("g");
    }

    /// The server admits the route once its subagent row projects, which can trail the start record: a running
    /// subagent not there yet is still being waited for, an ended one is missing.
    /// A poll inside the interval repeats the last verdict rather than an empty success, which the chat
    /// would read as the refusal lifting.
    [Test]
    [Arguments(true, false, FeedStatus.Ok)]
    [Arguments(false, false, FeedStatus.Missing)]
    [Arguments(true, true, FeedStatus.Failed)]
    public async Task A_verdict_stands_until_the_next_fetch(bool running, bool fails, FeedStatus status) {
        var server = new Server { Missing = !fails, FailRequest = fails ? 1 : null };
        var clock = new FakeTimeProvider();
        using var feed = new RemoteSubagentFeed("s1", "a1", "claude", server.Read, () => running, clock, _ => { });

        var first = feed.ReadAppended();
        clock.Advance(RemoteSubagentFeed.PollInterval / 2);
        var throttled = feed.ReadAppended();

        await Assert.That((first.Status, throttled.Status, throttled.Failure, server.Requests.Count)).IsEqualTo((status, status, first.Failure, 1));
        server.Missing = false;
        server.Events.Add(Text(0, "a"));
        clock.Advance(RemoteSubagentFeed.PollInterval);
        await Assert.That(Texts(feed.ReadAppended())).IsEqualTo("a");
        clock.Advance(RemoteSubagentFeed.PollInterval / 2);
        var after = feed.ReadAppended();
        await Assert.That((after.Status, after.Lines.Count)).IsEqualTo((FeedStatus.Ok, 0));
    }

    /// An ended subagent the server still cannot find settles like one whose last page is in, so its polls slow down.
    [Test]
    public async Task An_ended_subagent_the_server_cannot_find_is_polled_at_the_ended_pace() {
        var server = new Server { Missing = true };
        var clock = new FakeTimeProvider();
        using var feed = new RemoteSubagentFeed("s1", "a1", "claude", server.Read, () => false, clock, _ => { });

        feed.ReadAppended();
        clock.Advance(RemoteSubagentFeed.PollInterval);
        feed.ReadAppended();
        clock.Advance(RemoteSubagentFeed.PollInterval);
        feed.ReadAppended();
        await Assert.That(server.Requests.Count).IsEqualTo(2);

        clock.Advance(RemoteSubagentFeed.EndedPollInterval);
        feed.ReadAppended();
        await Assert.That(server.Requests.Count).IsEqualTo(3);
    }

    /// A stream whose oldest events have aged out numbers its first kept event above zero; the feed still pages
    /// by how many it has received, so nothing after it is skipped.
    [Test]
    public async Task A_stream_that_starts_above_zero_is_read_whole() {
        var server = new Server { PageSize = 2 };
        server.Events.AddRange([Text(100, "a"), Text(101, "b"), Text(102, "c")]);
        var clock = new FakeTimeProvider();
        using var feed = new RemoteSubagentFeed("s1", "a1", "claude", server.Read, () => true, clock, _ => { });

        await Assert.That(Texts(feed.ReadAppended())).IsEqualTo("a,b,c");
        server.Events.Add(Text(103, "d"));
        clock.Advance(RemoteSubagentFeed.PollInterval);
        await Assert.That(Texts(feed.ReadAppended())).IsEqualTo("d");
    }

    /// The chat drops a failed read's lines, so a failure past a page already read keeps that page and
    /// the next poll resumes after it.
    [Test]
    public async Task A_failure_after_a_page_keeps_that_page() {
        var server = new Server { PageSize = 2, FailRequest = 2 };
        server.Events.AddRange([Text(0, "a"), Text(1, "b"), Text(2, "c")]);
        var clock = new FakeTimeProvider();
        using var feed = new RemoteSubagentFeed("s1", "a1", "claude", server.Read, () => true, clock, _ => { });

        var first = feed.ReadAppended();
        await Assert.That(first.Status).IsEqualTo(FeedStatus.Ok);
        await Assert.That(Texts(first)).IsEqualTo("a,b");
        // The page was admitted, so it stays copyable although the read behind it failed.
        await Assert.That(first.CopyRevision).IsNotNull();
        await Assert.That(feed.CanCopy(first.CopyRevision!.Value)).IsTrue();

        clock.Advance(RemoteSubagentFeed.PollInterval);
        await Assert.That(Texts(feed.ReadAppended())).IsEqualTo("c");
    }

    [Test]
    public async Task Only_a_refusal_revokes_reading_access_and_an_admitted_read_restores_it() {
        var server = new Server { FailRequest = 1 };
        server.Events.Add(Text(0, "one"));
        var clock = new FakeTimeProvider();
        using var access = new BehaviorSubject<SessionAccessState>(SessionAccessState.Established);
        using var feed = new RemoteSubagentFeed("s1", "a1", "claude", server.Read, () => true, clock, _ => { }, access);

        await Assert.That(feed.ReadAppended().Status).IsEqualTo(FeedStatus.Failed);
        await Assert.That(feed.ReadingAccessRevoked).IsFalse();

        server.Unauthorized = true;
        clock.Advance(RemoteSubagentFeed.PollInterval);
        feed.ReadAppended();
        await Assert.That(feed.ReadingAccessRevoked).IsTrue();

        server.Unauthorized = false;
        clock.Advance(RemoteSubagentFeed.PollInterval);
        await Assert.That(feed.ReadAppended().CopyRevision).IsNotNull();
        await Assert.That(feed.ReadingAccessRevoked).IsFalse();
    }

    [Test]
    public async Task A_child_copy_revision_requires_parent_access_and_an_admitted_child_read() {
        var server = new Server();
        server.Events.Add(Text(0, "one"));
        var clock = new FakeTimeProvider();
        using var access = new BehaviorSubject<SessionAccessState>(SessionAccessState.Established);
        var currentSession = true;
        using var feed = new RemoteSubagentFeed("s1", "a1", "claude", server.Read, () => true, clock, _ => { }, access, () => currentSession);

        var initial = feed.ReadAppended();
        await Assert.That(initial.Status).IsEqualTo(FeedStatus.Ok);
        await Assert.That(initial.CopyRevision).IsNotNull();
        var previous = initial.CopyRevision!.Value;
        await Assert.That(feed.CanCopy(previous)).IsTrue();

        access.OnNext(SessionAccessState.Denied);
        await Assert.That(feed.CanCopy(previous)).IsFalse();
        access.OnNext(SessionAccessState.Established);
        await Assert.That(feed.CanCopy(previous)).IsFalse();

        clock.Advance(RemoteSubagentFeed.PollInterval);
        var fresh = feed.ReadAppended().CopyRevision;
        await Assert.That(fresh).IsNotNull();
        await Assert.That(feed.CanCopy(previous)).IsFalse();
        await Assert.That(feed.CanCopy(fresh!.Value)).IsTrue();

        currentSession = false;
        await Assert.That(feed.CanCopy(fresh.Value)).IsFalse();
    }

    [Test]
    public async Task Rows_loaded_under_one_account_are_replaced_before_another_can_copy_them() {
        var server = new Server();
        server.Events.Add(Text(0, "one"));
        var clock = new FakeTimeProvider();
        var account = 1;
        using var feed = new RemoteSubagentFeed("s1", "a1", "claude", server.Read, () => true, clock, _ => { }, account: () => account);

        var revision = feed.ReadAppended().CopyRevision!.Value;
        await Assert.That(feed.CanCopy(revision)).IsTrue();

        account = 2;
        await Assert.That(feed.CanCopy(revision)).IsFalse();
        clock.Advance(RemoteSubagentFeed.PollInterval);
        var replayed = feed.ReadAppended();
        await Assert.That(replayed.Status).IsEqualTo(FeedStatus.Reset);
        await Assert.That(Texts(replayed)).IsEqualTo("one");
        await Assert.That(feed.CanCopy(revision)).IsFalse();
        await Assert.That(replayed.CopyRevision is { } again && feed.CanCopy(again)).IsTrue();

        // A page fetched while the account changes stays with the account it was read as.
        server.Events.Add(Text(1, "two"));
        server.OnRead = () => account = 3;
        clock.Advance(RemoteSubagentFeed.PollInterval);
        var during = feed.ReadAppended().CopyRevision;
        await Assert.That(during is { } stale && feed.CanCopy(stale)).IsFalse();
    }

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_subagent_selection_made_under_one_account_does_not_copy_under_another() => AvaloniaSession.RunOnUiAsync(async () => {
        var server = new Server();
        server.Events.Add(Text(0, "child reply"));
        var time = new FakeTimeProvider();
        var runs = new SessionRuns(time);
        runs.Apply(new([], [], [new RunSignal.Started("c1", "Explore", "Map", time.GetUtcNow()), new RunSignal.Identified("c1", "a1")]));
        var account = 1;
        var pane = new SubagentPaneViewModel(
            runs, runs.Rows.Single(), "Parent", AgentOrigin.Remote, "parent", "claude", "s1/a1",
            _ => new RemoteSubagentFeed("s1", "a1", "claude", server.Read, () => true, time, _ => { }, account: () => account),
            new RecordingOpener(), time, new FakePermissionService(), () => { });
        try {
            await WorkspaceFixtures.WaitUntilAsync(() => pane.Chat.Items.OfType<AssistantTextItem>().Any(), what: "the child's reply");
            var reply = pane.Chat.Items.OfType<AssistantTextItem>().Single();
            var text = pane.Chat.Selection.Read(reply);
            pane.Chat.Selection.Set(ChatSelection.Point.At(reply, text, 0), ChatSelection.Point.At(reply, text, text.Length));
            await Assert.That(pane.Chat.Selection.CopyText()).IsEqualTo("child reply");

            account = 2;
            await Assert.That(pane.Chat.Selection.CopyText()).IsNull();
            var before = reply;
            time.Advance(RemoteSubagentFeed.PollInterval);
            await WorkspaceFixtures.WaitUntilAsync(() => pane.Chat.Items.OfType<AssistantTextItem>().Any(item => !ReferenceEquals(item, before)),
                what: "the child's rows read again under the new account");
            var replayed = pane.Chat.Items.OfType<AssistantTextItem>().Single();
            await Assert.That(pane.Chat.Selection.CopyText()).IsNull();
            pane.Chat.Selection.Set(ChatSelection.Point.At(replayed, text, 0), ChatSelection.Point.At(replayed, text, text.Length));
            await Assert.That(pane.Chat.Selection.CopyText()).IsEqualTo("child reply");
        } finally {
            await pane.TeardownAsync();
        }
    });

    [Test]
    public async Task An_ended_subagent_the_server_cannot_find_during_a_replay_slows_to_the_ended_pace() {
        var server = new Server();
        server.Events.Add(Text(0, "one"));
        var clock = new FakeTimeProvider();
        var account = 1;
        using var feed = new RemoteSubagentFeed("s1", "a1", "claude", server.Read, () => false, clock, _ => { }, account: () => account);
        feed.ReadAppended();

        account = 2;
        server.Missing = true;
        for (var poll = 0; poll < 3; poll++) {
            clock.Advance(RemoteSubagentFeed.PollInterval);
            feed.ReadAppended();
        }
        var requests = server.Requests.Count;
        clock.Advance(RemoteSubagentFeed.PollInterval);
        feed.ReadAppended();
        await Assert.That(server.Requests.Count).IsEqualTo(requests);
    }

    [Test]
    public async Task Rows_returned_without_a_grant_are_replaced_before_a_later_grant_covers_them() {
        var server = new Server();
        server.Events.Add(Text(0, "one"));
        var clock = new FakeTimeProvider();
        using var access = new BehaviorSubject<SessionAccessState>(SessionAccessState.Established);
        using var feed = new RemoteSubagentFeed("s1", "a1", "claude", server.Read, () => true, clock, _ => { }, access);

        // The parent's refusal lands while the first page is on its way.
        server.OnRead = () => access.OnNext(SessionAccessState.Denied);
        var refused = feed.ReadAppended();
        await Assert.That(Texts(refused)).IsEqualTo("one");
        await Assert.That(refused.CopyRevision).IsNull();

        server.OnRead = null;
        access.OnNext(SessionAccessState.Established);
        clock.Advance(RemoteSubagentFeed.PollInterval);
        var granted = feed.ReadAppended();
        await Assert.That(granted.Status).IsEqualTo(FeedStatus.Reset);
        await Assert.That(Texts(granted)).IsEqualTo("one");
        await Assert.That(granted.CopyRevision is { } revision && feed.CanCopy(revision)).IsTrue();
    }

    [Test]
    public async Task A_replay_refused_before_its_grant_replays_again_once_access_returns() {
        var server = new Server();
        server.Events.Add(Text(0, "one"));
        var clock = new FakeTimeProvider();
        using var access = new BehaviorSubject<SessionAccessState>(SessionAccessState.Established);
        var account = 1;
        using var feed = new RemoteSubagentFeed("s1", "a1", "claude", server.Read, () => true, clock, _ => { }, access, account: () => account);
        feed.ReadAppended();

        account = 2;
        server.OnRead = () => access.OnNext(SessionAccessState.Denied);
        clock.Advance(RemoteSubagentFeed.PollInterval);
        var refused = feed.ReadAppended();
        await Assert.That(refused.CopyRevision).IsNull();

        server.OnRead = null;
        account = 1;
        access.OnNext(SessionAccessState.Established);
        clock.Advance(RemoteSubagentFeed.PollInterval);
        var granted = feed.ReadAppended();
        await Assert.That(granted.Status).IsEqualTo(FeedStatus.Reset);
        await Assert.That(Texts(granted)).IsEqualTo("one");
    }

    [Test]
    public async Task A_replay_that_fails_starts_over_rather_than_appending_part_of_the_stream() {
        var server = new Server { PageSize = 1 };
        server.Events.Add(Text(0, "one"));
        server.Events.Add(Text(1, "two"));
        var clock = new FakeTimeProvider();
        var account = 1;
        using var feed = new RemoteSubagentFeed("s1", "a1", "claude", server.Read, () => true, clock, _ => { }, account: () => account);
        await Assert.That(Texts(feed.ReadAppended())).IsEqualTo("one,two");

        account = 2;
        server.FailRequest = server.Requests.Count + 2;
        clock.Advance(RemoteSubagentFeed.PollInterval);
        var failed = feed.ReadAppended();
        await Assert.That(failed.Status).IsEqualTo(FeedStatus.Failed);
        await Assert.That(failed.Lines).IsEmpty();

        clock.Advance(RemoteSubagentFeed.PollInterval);
        var replayed = feed.ReadAppended();
        await Assert.That(replayed.Status).IsEqualTo(FeedStatus.Reset);
        await Assert.That(Texts(replayed)).IsEqualTo("one,two");
    }
}
