using System.Globalization;
using System.Reactive.Disposables;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Cli.Core;
using Capacitor.Remote.Models;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions.Enums;
using static Capacitor.App.Tests.Unit.WorkspaceFixtures;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

/// One chat feed over every session a group links, merged by the group's timeline.
public class GroupTranscriptFeedTests {
    static readonly DateTimeOffset T0 = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    /// A group whose entry reads the test completes, and sub-feeds it drives by hand.
    sealed class Rig : IDisposable {
        public readonly BehaviorSubject<GroupChatState?> State;
        public readonly FakeTimeProvider Time = new();
        public readonly Dictionary<string, FakePagedFeed> Feeds = new(StringComparer.Ordinal);
        public readonly List<string> Opened = [];
        public readonly List<string> Logged = [];
        public readonly List<BooleanDisposable> Leases = [];
        public readonly Source Group;
        public readonly GroupTranscriptFeed Feed;
        List<GroupChatEntryDto> _entries = [];

        public Rig(GroupChatDetailDto? detail = null, params GroupChatEntryDto[] entries) {
            _entries = [.. entries];
            State = new(new GroupChatState(detail ?? Detail(), _entries));
            Group = new Source(this);
            Feed = new GroupTranscriptFeed(Group, Open, Label, Time, Logged.Add);
        }

        IPagedTranscriptFeed Open(string sessionId) {
            Opened.Add(sessionId);
            var feed = new FakePagedFeed();
            Feeds[sessionId] = feed;
            var lease = new BooleanDisposable();
            Leases.Add(lease);
            return new LeasedTranscriptFeed(feed, lease);
        }

        public GroupChatDetailDto CurrentDetail => State.Value!.Detail;

        /// Completes the oldest outstanding entries read, after the entries it returns land in the state.
        public void CompleteRefresh(params GroupChatEntryDto[] added) {
            _entries = [.. _entries, .. added];
            State.OnNext(new GroupChatState(CurrentDetail, _entries));
            var pending = Group.Pending[0];
            Group.Pending.RemoveAt(0);
            pending.SetResult();
        }

        /// Entries that arrive with a nudge rather than through a read this feed asked for.
        public void Add(params GroupChatEntryDto[] added) {
            _entries = [.. _entries, .. added];
            State.OnNext(new GroupChatState(CurrentDetail, _entries));
        }

        public void SetDetail(GroupChatDetailDto detail) => State.OnNext(new GroupChatState(detail, _entries));

        /// The first window of every linked session is in and the first entries read is done.
        public FeedRead Ready(IReadOnlyList<ProjectedLine>? host = null, IReadOnlyList<ProjectedLine>? codex = null) {
            CompleteRefresh();
            Feeds["h"].Seed(false, [.. host ?? Opening()]);
            Feeds["c"].Seed(false, [.. codex ?? []]);
            return Feed.ReadAppended();
        }

        public void Dispose() => Feed.Dispose();
    }

    sealed class Source(Rig rig) : IGroupChatFeedSource {
        public readonly List<TaskCompletionSource> Pending = [];
        public int Refreshes;
        public IObservable<GroupChatState?> State => rig.State;

        public Task RefreshEntriesAsync(CancellationToken ct) {
            Refreshes++;
            var read = new TaskCompletionSource();
            Pending.Add(read);
            return read.Task;
        }
    }

    [Test]
    public async Task The_first_read_waits_for_every_session_and_the_entries() {
        using var rig = new Rig();
        rig.CompleteRefresh();
        rig.Feeds["h"].Seed(false, [.. Opening()]);

        var early = rig.Feed.ReadAppended();
        await Assert.That(early.Status).IsEqualTo(FeedStatus.Ok);
        await Assert.That(early.Lines).IsEmpty();

        rig.Feeds["c"].Seed(false);
        var first = rig.Feed.ReadAppended();
        await Assert.That(first.Status).IsEqualTo(FeedStatus.Reset);
        await Assert.That(Texts(first.Lines)).IsEquivalentTo(new[] { "fix it", "done" }, CollectionOrdering.Matching);
        await Assert.That(first.SnapshotOffset).IsEqualTo(rig.Feed.CurrentOffset);
    }

    [Test]
    public async Task The_first_read_waits_for_the_first_entries_read() {
        using var rig = new Rig();
        rig.Feeds["h"].Seed(false, [.. Opening()]);
        rig.Feeds["c"].Seed(false);

        await Assert.That(rig.Feed.ReadAppended().Lines).IsEmpty();
        rig.CompleteRefresh();
        await Assert.That(rig.Feed.ReadAppended().Status).IsEqualTo(FeedStatus.Reset);
    }

    [Test]
    public async Task A_missing_session_counts_as_empty_and_is_logged_once() {
        using var rig = new Rig();
        rig.CompleteRefresh();
        rig.Feeds["h"].Seed(false, [.. Opening()]);
        rig.Feeds["c"].Refuse(FeedStatus.Missing);

        await Assert.That(rig.Feed.ReadAppended().Status).IsEqualTo(FeedStatus.Reset);
        rig.Feeds["c"].Refuse(FeedStatus.Missing);
        rig.Feed.ReadAppended();
        await Assert.That(rig.Logged.Count(l => l.Contains("\"c\"", StringComparison.Ordinal))).IsEqualTo(1);
    }

    [Test]
    public async Task A_divider_appends_without_a_reset() {
        using var rig = new Rig();
        rig.Ready();

        rig.Add(MainChanged(1, T0.AddSeconds(5), "codex"));
        var read = rig.Feed.ReadAppended();

        await Assert.That(read.Status).IsEqualTo(FeedStatus.Ok);
        await Assert.That(Texts(read.Lines)).IsEquivalentTo(new[] { "Codex is now the main agent" }, CollectionOrdering.Matching);
        await Assert.That(read.Lines[0].Offset).IsEqualTo(rig.Feed.CurrentOffset!.Value - 1);
    }

    [Test]
    public async Task A_run_waits_for_the_entries_read_that_follows_it() {
        using var rig = new Rig(null, MainChanged(1, T0.AddSeconds(5), "codex"));
        rig.Ready();
        var refreshes = rig.Group.Refreshes;

        rig.Feeds["c"].Append(Prompt(1, T0.AddSeconds(8), "<envelope>…go on"), Text(2, T0.AddSeconds(9), "on it"));
        var held = rig.Feed.ReadAppended();
        await Assert.That(held.Status).IsEqualTo(FeedStatus.Ok);
        await Assert.That(held.Lines).IsEmpty();
        await Assert.That(rig.Group.Refreshes).IsEqualTo(refreshes + 1);

        rig.CompleteRefresh(Message(2, T0.AddSeconds(6), "go on"));
        var released = held;
        await WaitUntilAsync(() => (released = rig.Feed.ReadAppended()).Lines.Count > 0, what: "the hold released");
        await Assert.That(released.Status).IsEqualTo(FeedStatus.Ok);
        await Assert.That(Texts(released.Lines)).IsEquivalentTo(new[] { "go on", "Codex", "on it" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task An_entries_read_that_never_returns_releases_the_run_after_the_wait() {
        using var rig = new Rig(null, MainChanged(1, T0.AddSeconds(5), "codex"));
        rig.Ready();

        rig.Feeds["c"].Append(Prompt(1, T0.AddSeconds(8), "<envelope>…go on"), Text(2, T0.AddSeconds(9), "on it"));
        await Assert.That(rig.Feed.ReadAppended().Lines).IsEmpty();
        rig.Time.Advance(GroupTranscriptFeed.EntryWait - TimeSpan.FromMilliseconds(1));
        await Assert.That(rig.Feed.ReadAppended().Lines).IsEmpty();

        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await Assert.That(Texts(rig.Feed.ReadAppended().Lines)).IsEquivalentTo(new[] { "Codex", "on it" }, CollectionOrdering.Matching);
    }

    /// An entries read slower than the wait lets the run through first, so its late message resets the chat. The
    /// snapshot sits at that message, not past it, so the chat can still match it to the send that posted it.
    [Test]
    public async Task A_late_message_resets_with_its_line_after_the_snapshot() {
        using var rig = new Rig(null, MainChanged(1, T0.AddSeconds(5), "codex"));
        rig.Ready();
        rig.Feeds["c"].Append(Prompt(1, T0.AddSeconds(8), "<envelope>…go on"), Text(2, T0.AddSeconds(9), "on it"));
        rig.Feed.ReadAppended();
        rig.Time.Advance(GroupTranscriptFeed.EntryWait);
        await Assert.That(Texts(rig.Feed.ReadAppended().Lines)).Contains("on it");

        rig.CompleteRefresh(Message(2, T0.AddSeconds(6), "go on"));
        var reset = rig.Feed.ReadAppended();

        await Assert.That(reset.Status).IsEqualTo(FeedStatus.Reset);
        var echo = reset.Lines.Single(l => l.Projection.Envelopes[0].Text == "go on");
        await Assert.That(echo.Offset).IsGreaterThanOrEqualTo(reset.SnapshotOffset!.Value);
        await Assert.That(reset.Lines.Where(l => l.Offset < reset.SnapshotOffset).Select(l => l.Projection.Envelopes[0].Text))
            .Contains("Codex is now the main agent");
    }

    [Test]
    public async Task The_same_agents_next_run_appends_without_a_header() {
        using var rig = new Rig(null, MainChanged(1, T0.AddSeconds(5), "codex"));
        var first = rig.Ready(codex: [Prompt(1, T0.AddSeconds(8), "<envelope>…a"), Text(2, T0.AddSeconds(9), "first")]);
        await Assert.That(Texts(first.Lines)).IsEquivalentTo(new[] { "fix it", "done", "Codex is now the main agent", "Codex", "first" }, CollectionOrdering.Matching);

        rig.Feeds["c"].Append(Prompt(3, T0.AddSeconds(10), "<envelope>…b"), Text(4, T0.AddSeconds(11), "second"));
        await Assert.That(rig.Feed.ReadAppended().Lines).IsEmpty();
        rig.Time.Advance(GroupTranscriptFeed.EntryWait);
        var read = rig.Feed.ReadAppended();

        await Assert.That(read.Status).IsEqualTo(FeedStatus.Ok);
        await Assert.That(Texts(read.Lines)).IsEquivalentTo(new[] { "second" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_line_out_of_order_resets_rather_than_misplacing() {
        using var rig = new Rig(null, MainChanged(1, T0.AddSeconds(5), "codex"), Message(2, T0.AddSeconds(6), "go on"));
        var first = rig.Ready(codex: [Prompt(1, T0.AddSeconds(8), "<envelope>…go on"), Text(2, T0.AddSeconds(9), "on it")]);
        await Assert.That(Texts(first.Lines)[^1]).IsEqualTo("on it");

        rig.Feeds["h"].Append(Text(3, T0.AddSeconds(7), "late host"));
        var read = rig.Feed.ReadAppended();

        await Assert.That(read.Status).IsEqualTo(FeedStatus.Reset);
        var texts = Texts(read.Lines);
        await Assert.That(texts.IndexOf("late host")).IsLessThan(texts.IndexOf("on it"));
    }

    /// An entry recorded while the main's run streams sits at its own time; the run's later lines then append below it.
    [Test]
    [Arguments(GroupChatEntryKinds.Message)]
    [Arguments(GroupChatEntryKinds.MainChanged)]
    [Arguments(GroupChatEntryKinds.ParticipantJoined)]
    public async Task An_entry_recorded_mid_run_keeps_the_runs_later_lines_appending(string kind) {
        using var rig = new Rig(null, MainChanged(1, T0.AddSeconds(5), "codex"), Message(2, T0.AddSeconds(6), "go on"));
        rig.Ready(codex: [Prompt(1, T0.AddSeconds(8), "<envelope>…go on"), Text(2, T0.AddSeconds(9), "on it")]);
        var entry = kind switch {
            GroupChatEntryKinds.Message => Message(3, T0.AddSeconds(10), "and this"),
            GroupChatEntryKinds.MainChanged => MainChanged(3, T0.AddSeconds(10), "host"),
            _ => MainChanged(3, T0.AddSeconds(10), "codex") with { Kind = GroupChatEntryKinds.ParticipantJoined },
        };
        rig.Add(entry);
        await Assert.That(rig.Feed.ReadAppended().Status).IsEqualTo(FeedStatus.Ok);

        foreach (var (offset, text) in new[] { (3L, "still going"), (4L, "and done") }) {
            rig.Feeds["c"].Append(Text(offset, T0.AddSeconds(10 + offset), text));
            var read = rig.Feed.ReadAppended();

            await Assert.That(read.Status).IsEqualTo(FeedStatus.Ok);
            await Assert.That(Texts(read.Lines)[^1]).IsEqualTo(text);
        }
    }

    [Test]
    public async Task A_newly_linked_session_is_opened() {
        using var rig = new Rig();
        rig.Ready();
        var detail = rig.CurrentDetail with {
            Participants = [.. rig.CurrentDetail.Participants,
                new() { ParticipantId = "gemini", Vendor = "gemini", Model = "", State = "live", SessionId = "g2", EarlierSessionIds = ["g1"] }],
        };

        rig.SetDetail(detail);
        rig.SetDetail(detail with { MainParticipantId = "gemini" });

        await Assert.That(rig.Opened).IsEquivalentTo(new[] { "c", "g1", "g2", "h" });
        await Assert.That(rig.Opened.Count(id => id == "g2")).IsEqualTo(1);
    }

    [Test]
    public async Task A_group_without_a_host_session_opens_no_host_feed() {
        using var rig = new Rig(Detail() with { HostSessionId = null, HostCutoffEventNumber = null,
            Participants = [Detail().Participants[0] with { SessionId = null }, Detail().Participants[1]] });

        await Assert.That(rig.Opened).IsEquivalentTo(new[] { "c" });
        rig.CompleteRefresh();
        rig.Feeds["c"].Seed(false);
        await Assert.That(rig.Feed.ReadAppended().Status).IsEqualTo(FeedStatus.Reset);
    }

    /// Until the server bounds the introduction, the introduced session shows nothing; once bounded, the guest's work arrives.
    [Test]
    public async Task An_unbounded_introduction_holds_the_guests_session_until_bounded() {
        var codex = Detail().Participants[1] with { IntroducedSessionId = "c" };
        using var rig = new Rig(Detail() with { Participants = [Detail().Participants[0], codex] },
            MainChanged(1, T0.AddSeconds(5), "codex"), Message(2, T0.AddSeconds(6), "go on"));

        var first = rig.Ready(codex: [
            Prompt(1, T0.AddSeconds(3), "<intro>"), Text(2, T0.AddSeconds(4), "understood"),
            Prompt(3, T0.AddSeconds(8), "<envelope>…go on"), Text(4, T0.AddSeconds(9), "on it"),
        ]);
        await Assert.That(Texts(first.Lines)).IsEquivalentTo(new[] { "fix it", "done", "Codex is now the main agent", "go on" }, CollectionOrdering.Matching);

        rig.SetDetail(rig.CurrentDetail with { Participants = [Detail().Participants[0], codex with { IntroducedThrough = 2 }] });
        var bounded = rig.Feed.ReadAppended();

        await Assert.That(bounded.Status).IsEqualTo(FeedStatus.Ok);
        await Assert.That(Texts(bounded.Lines)).IsEquivalentTo(new[] { "Codex", "on it" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_guests_introduction_never_reaches_the_chat() {
        var detail = Detail() with { Participants = [Detail().Participants[0], Detail().Participants[1] with { IntroducedSessionId = "c", IntroducedThrough = 2 }] };
        using var rig = new Rig(detail, MainChanged(1, T0.AddSeconds(5), "codex"), Message(2, T0.AddSeconds(6), "go on"));

        var first = rig.Ready(codex: [
            Prompt(1, T0.AddSeconds(3), "<intro>"), Text(2, T0.AddSeconds(4), "understood"),
            Prompt(3, T0.AddSeconds(8), "<envelope>…go on"), Text(4, T0.AddSeconds(9), "on it"),
        ]);

        await Assert.That(Texts(first.Lines)).IsEquivalentTo(new[] { "fix it", "done", "Codex is now the main agent", "go on", "Codex", "on it" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Disposing_releases_every_session_lease() {
        var rig = new Rig();
        rig.Ready();

        rig.Dispose();

        await Assert.That(rig.Leases.All(l => l.IsDisposed)).IsTrue();
        await Assert.That(rig.Feeds.Values.All(f => f.Disposals == 1)).IsTrue();
    }

    [Test]
    public async Task Each_session_opens_with_a_bounded_window() {
        var lane = new FakeServerLane();
        var time = new FakeTimeProvider();
        using var access = new SessionAccessService(lane, time);
        lane.StatusSubject.OnNext(new ServerLaneStatus(ServerLaneState.Connected, Subject: "u1", Epoch: 1));
        var server = new FakeSessionEvents([.. Enumerable.Range(0, 1000).Select(static i =>
            RemoteFixtures.Event(i, CanonicalEventTypes.AssistantTextGenerated, $$"""{"content":"m{{i}}"}"""))]);

        var feed = GroupTranscriptFeed.OpenSession("h", "claude", access, server.Reader, lane, time, _ => { });
        await WaitUntilAsync(() => lane.Tails.Count == 1, what: "the seed and tail");

        await Assert.That(server.Tails).IsEquivalentTo(new[] { GroupTranscriptFeed.SessionWindow });
        await Assert.That(server.Requests.Max(r => r.Limit)).IsLessThanOrEqualTo(GroupTranscriptFeed.SessionWindow);
        await Assert.That(feed.HasOlder).IsTrue();

        feed.Dispose();
        await WaitUntilAsync(() => lane.ChatUnsubscribes.Contains("h"), what: "the lease released");
    }

    [Test]
    public async Task Lines_below_the_floor_wait_for_older_pages() {
        using var rig = new Rig(null, MainChanged(1, T0.AddSeconds(5), "codex"));
        rig.CompleteRefresh();
        rig.Feeds["h"].Seed(true, Text(10, T0.AddSeconds(10), "host ten"), Text(11, T0.AddSeconds(12), "host twelve"));
        rig.Feeds["c"].Seed(false, Prompt(1, T0.AddSeconds(6), "<envelope>…a"), Text(2, T0.AddSeconds(7), "codex seven"),
            Prompt(3, T0.AddSeconds(11), "<envelope>…b"), Text(4, T0.AddSeconds(11), "codex eleven"));

        var first = rig.Feed.ReadAppended();

        await Assert.That(first.Status).IsEqualTo(FeedStatus.Reset);
        var texts = Texts(first.Lines);
        await Assert.That(texts).DoesNotContain("codex seven");
        await Assert.That(texts).DoesNotContain("Codex is now the main agent");
        await Assert.That(texts).Contains("codex eleven");
        await Assert.That(rig.Feed.HasOlder).IsTrue();
    }

    [Test]
    public async Task Requesting_older_pages_the_session_that_defines_the_floor() {
        using var rig = new Rig();
        rig.CompleteRefresh();
        rig.Feeds["h"].Seed(true, Text(10, T0.AddSeconds(10), "host ten"));
        rig.Feeds["c"].Seed(true, Prompt(1, T0.AddSeconds(6), "<envelope>…a"), Text(2, T0.AddSeconds(7), "codex seven"));
        rig.Feed.ReadAppended();

        await Assert.That(rig.Feed.RequestOlder()).IsTrue();

        await Assert.That(rig.Feeds["h"].OlderRequests).IsEqualTo(1);
        await Assert.That(rig.Feeds["c"].OlderRequests).IsEqualTo(0);
    }

    /// A session whose window holds no timed line sets no floor, yet still has older lines to bring in.
    [Test]
    public async Task Requesting_older_pages_a_session_with_no_timed_line() {
        using var rig = new Rig();
        rig.CompleteRefresh();
        var untimed = new ProjectedLine(new ChatProjectionResult([new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "untimed")], [], []), 10);
        rig.Feeds["h"].Seed(true, untimed);
        rig.Feeds["c"].Seed(false, Prompt(1, T0.AddSeconds(6), "<envelope>…a"), Text(2, T0.AddSeconds(7), "codex seven"));
        rig.Feed.ReadAppended();

        await Assert.That(rig.Feed.RequestOlder()).IsTrue();
        await Assert.That(rig.Feeds["h"].OlderRequests).IsEqualTo(1);
    }

    [Test]
    public async Task An_older_page_prepends_without_a_reset() {
        using var rig = new Rig(null, MainChanged(1, T0.AddSeconds(5), "codex"));
        rig.CompleteRefresh();
        rig.Feeds["h"].Seed(true, Prompt(10, T0.AddSeconds(10), "<envelope>…x"), Text(11, T0.AddSeconds(10), "host ten"));
        rig.Feeds["c"].Seed(false, Prompt(1, T0.AddSeconds(6), "<envelope>…a"), Text(2, T0.AddSeconds(7), "codex seven"),
            Prompt(3, T0.AddSeconds(11), "<envelope>…b"), Text(4, T0.AddSeconds(11), "codex eleven"));
        var first = rig.Feed.ReadAppended();
        await Assert.That(Texts(first.Lines)).IsEquivalentTo(new[] {
            "Claude", "Claude answered a message sent before the switch", "host ten", "Codex", "codex eleven",
        }, CollectionOrdering.Matching);
        var firstOffset = first.Lines[0].Offset;

        rig.Feeds["h"].PageOlder(false, Prompt(3, T0.AddSeconds(8), "<envelope>…y"), Text(4, T0.AddSeconds(8), "host eight"));
        var read = rig.Feed.ReadAppended();

        await Assert.That(read.Status).IsEqualTo(FeedStatus.Ok);
        await Assert.That(read.Lines).IsEmpty();
        await Assert.That(Texts(read.Older)).IsEquivalentTo(new[] {
            "Codex is now the main agent", "Codex", "codex seven", "Claude", "Claude answered a message sent before the switch", "host eight",
        }, CollectionOrdering.Matching);
        await Assert.That(read.Older[^1].Offset).IsLessThan(firstOffset);
        for (var i = 1; i < read.Older.Count; i++) await Assert.That(read.Older[i].Offset).IsGreaterThan(read.Older[i - 1].Offset);
    }

    /// <summary>A session's older page fetched but not yet read counts as already asked for, so a bookmark waiting on it
    /// does not ask again or read the group as exhausted.</summary>
    [Test]
    public async Task A_sessions_fetched_older_page_is_undrained_until_read() {
        using var rig = new Rig();
        rig.Ready();
        IPagedTranscriptFeed feed = rig.Feed;
        await Assert.That(feed.HasUndrainedOlder).IsFalse();

        rig.Feeds["c"].PageOlder(false, Text(1, T0.AddSeconds(-90), "older"));
        await Assert.That(feed.HasUndrainedOlder).IsTrue();

        rig.Feed.ReadAppended();
        await Assert.That(feed.HasUndrainedOlder).IsFalse();
    }

    [Test]
    public async Task HasOlder_ends_when_every_session_is_exhausted() {
        using var rig = new Rig();
        rig.CompleteRefresh();
        rig.Feeds["h"].Seed(true, Text(10, T0.AddSeconds(10), "host ten"));
        rig.Feeds["c"].Seed(true, Text(1, T0.AddSeconds(6), "codex six"));
        rig.Feed.ReadAppended();
        await Assert.That(rig.Feed.HasOlder).IsTrue();

        rig.Feeds["h"].PageOlder(false);
        rig.Feed.ReadAppended();
        await Assert.That(rig.Feed.HasOlder).IsTrue();

        rig.Feeds["c"].PageOlder(false);
        rig.Feed.ReadAppended();
        await Assert.That(rig.Feed.HasOlder).IsFalse();
        await Assert.That(rig.Feed.RequestOlder()).IsFalse();
    }

    /// A streamed line within the rebuild interval of the last read waits for it, so a busy group rebuilds at most once
    /// per interval however fast its sessions write.
    [Test]
    public async Task Lines_streamed_right_after_a_read_wake_the_chat_once_the_interval_passes() {
        using var rig = new Rig(null, MainChanged(1, T0.AddSeconds(5), "codex"), Message(2, T0.AddSeconds(6), "go on"));
        rig.Ready(codex: [Prompt(1, T0.AddSeconds(8), "<envelope>…go on"), Text(2, T0.AddSeconds(9), "on it")]);
        var wakes = 0;
        rig.Feed.Changed += () => wakes++;

        rig.Feeds["c"].Append(Text(3, T0.AddSeconds(10), "a"));
        rig.Feeds["c"].Append(Text(4, T0.AddSeconds(11), "b"));
        await Assert.That(wakes).IsEqualTo(0);
        await Assert.That(rig.Feed.HasPendingChanges).IsFalse();

        rig.Time.Advance(GroupTranscriptFeed.RebuildInterval);
        await Assert.That(wakes).IsEqualTo(1);
        await Assert.That(rig.Feed.HasPendingChanges).IsTrue();
        await Assert.That(Texts(rig.Feed.ReadAppended().Lines)).IsEquivalentTo(new[] { "a", "b" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Any_change_wakes_the_chat() {
        using var rig = new Rig();
        var wakes = 0;
        rig.Feed.Changed += () => wakes++;

        rig.Feeds["h"].Seed(false);
        rig.Add(Message(1, T0, "hi"));
        rig.SetDetail(rig.CurrentDetail with { State = GroupChatStates.Closed });

        await Assert.That(wakes).IsEqualTo(3);
    }

    static IReadOnlyList<ProjectedLine> Opening() => [Prompt(1, T0.AddSeconds(-60), "fix it"), Text(2, T0.AddSeconds(-59), "done")];

    static string Label(string vendor) => vendor switch { "claude" => "Claude", "codex" => "Codex", _ => vendor };

    static List<string> Texts(IReadOnlyList<ProjectedLine> lines) => [.. lines.Select(l => l.Projection.Envelopes[0].Text ?? "")];

    static ProjectedLine Line(long offset, DateTimeOffset at, string kind, string text) =>
        new(new ChatProjectionResult([new AcpEventEnvelope(Kind: kind, Text: text, TimestampIso: at.ToString("O", CultureInfo.InvariantCulture))],
            kind == AcpEventKind.UserMessage ? [text] : [], []), offset);

    static ProjectedLine Prompt(long offset, DateTimeOffset at, string text) => Line(offset, at, AcpEventKind.UserMessage, text);

    static ProjectedLine Text(long offset, DateTimeOffset at, string text) => Line(offset, at, AcpEventKind.AssistantText, text);

    static GroupChatDetailDto Detail() => new() {
        GroupId = "g1", HostSessionId = "h", HostCutoffEventNumber = 2, State = GroupChatStates.Open,
        MainParticipantId = "host", DaemonName = "mac", CreatedAt = T0, Turns = [],
        Participants = [
            new() { ParticipantId = "host", Vendor = "claude", Model = "", IsHost = true, IsMain = true, State = "live", SessionId = "h" },
            new() { ParticipantId = "codex", Vendor = "codex", Model = "", State = "live", SessionId = "c" },
        ],
    };

    static GroupChatEntryDto Message(long cursor, DateTimeOffset at, string text) => new() {
        Cursor = cursor.ToString(CultureInfo.InvariantCulture), Kind = GroupChatEntryKinds.Message, At = at, Text = text,
        Author = new() { Kind = "user", Id = "u1", Display = "Roman" }, MessageId = Guid.NewGuid(),
    };

    static GroupChatEntryDto MainChanged(long cursor, DateTimeOffset at, string participantId) => new() {
        Cursor = cursor.ToString(CultureInfo.InvariantCulture), Kind = GroupChatEntryKinds.MainChanged, At = at, ParticipantId = participantId,
    };
}
