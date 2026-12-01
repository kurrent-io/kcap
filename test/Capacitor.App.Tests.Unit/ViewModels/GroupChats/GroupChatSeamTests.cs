using System.Reactive.Subjects;
using DynamicData;
using Capacitor.App.ViewModels;
using Capacitor.App.ViewModels.GroupChats;
using Capacitor.Client.GroupChats;
using Capacitor.Remote.Models;
using NSubstitute;
using TUnit.Assertions.Enums;
using static Capacitor.App.Tests.Unit.ViewModels.GroupChats.GroupChatRig;

namespace Capacitor.App.Tests.Unit.ViewModels.GroupChats;

/// A workspace follows the group its session hosts through one seam, and is untouched without one.
public class GroupChatSeamTests {
    static ChatSessionInfo Own(string? key = "s-host") => new("Running", "Running", "claude", "opus", null, null, false, "", key);

    static Task Run(Func<Task> body) => AvaloniaSession.WithImmediateRxScheduler(body);

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Without_a_group_the_seam_passes_everything_through() => Run(async () => {
        using var rig = new GroupChatRig(listedGroup: null);
        rig.Connect();
        var seam = new GroupChatSeam(rig.Session, rig.Directory);
        var own = Own();
        ChatSessionInfo? seen = null;
        using var _ = seam.Session(new BehaviorSubject<ChatSessionInfo>(own)).Subscribe(i => seen = i);
        string? sessionId = null;
        using var __ = seam.SessionIds(new BehaviorSubject<string?>("s-host")).Subscribe(i => sessionId = i);
        string? cards = null;
        using var ___ = seam.CardAgentIds("a1").Subscribe(i => cards = i);
        var ownFeed = new FakePagedFeed();
        var opened = new List<string>();

        var feeds = seam.Feeds(key => { opened.Add(key); return ownFeed; }, _ => new FakePagedFeed(), v => v, rig.Time, rig.Logged.Add)!;

        await Assert.That(seen).IsSameReferenceAs(own);
        await Assert.That(feeds("k")).IsSameReferenceAs(ownFeed);
        await Assert.That(opened).IsEquivalentTo(["k"]);
        await Assert.That(sessionId).IsEqualTo("s-host");
        await Assert.That(cards).IsEqualTo("a1");
        await Assert.That(seam.Feeds(null, _ => new FakePagedFeed(), v => v, rig.Time, rig.Logged.Add)).IsNull();
        await Assert.That(rig.Lane.GroupChatSubscribes).IsEmpty();
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_hosted_group_rewrites_the_feed_key_once() => Run(async () => {
        using var rig = new GroupChatRig();
        var seam = new GroupChatSeam(rig.Session, rig.Directory);
        var keys = new List<string>();
        using var _ = seam.Session(new BehaviorSubject<ChatSessionInfo>(Own())).Subscribe(i => keys.Add(i.FeedKey ?? ""));

        await rig.ReadyAsync();
        rig.Nudge();
        await Until(() => rig.Client.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IGroupChatClient.GetAsync)) == 2);

        await Assert.That(keys).IsEquivalentTo(["s-host", "s-host#group:g1"], CollectionOrdering.Matching);
        await Assert.That(rig.Lane.GroupChatSubscribes).IsEquivalentTo(["g1"]);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_main_change_keeps_the_feed_key() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Directory.Rows.AddOrUpdate(GuestRow("a2", "codex", status: "Idle"));
        var seam = new GroupChatSeam(rig.Session, rig.Directory);
        ChatSessionInfo? seen = null;
        using var _ = seam.Session(new BehaviorSubject<ChatSessionInfo>(Own())).Subscribe(i => seen = i);
        await rig.ReadyAsync();

        rig.Detail = DetailWith("codex");
        rig.Nudge();
        await Until(() => seen?.Vendor == "codex");

        await Assert.That(seen!.FeedKey).IsEqualTo("s-host#group:g1");
        await Assert.That(seen.Status).IsEqualTo("Idle");
        await Assert.That(seen.Model).IsEqualTo("gpt-5");
        await Assert.That(seen.TakesAttachments).IsFalse();
    });

    /// A detail naming no main, or no participants at all, reads as the host's and keeps every stream alive.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_detail_without_a_main_reads_as_the_hosts() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Detail = DetailWith("host") with { Participants = [] };
        var seam = new GroupChatSeam(rig.Session, rig.Directory);
        ChatSessionInfo? seen = null;
        using var _ = seam.Session(new BehaviorSubject<ChatSessionInfo>(Own())).Subscribe(i => seen = i);
        string? sessionId = null;
        using var __ = seam.SessionIds(new BehaviorSubject<string?>("s-host")).Subscribe(i => sessionId = i);
        string? cards = null;
        using var ___ = seam.CardAgentIds("a1").Subscribe(i => cards = i);
        await rig.ReadyAsync();

        await Assert.That(seen!.FeedKey).IsEqualTo("s-host#group:g1");
        await Assert.That(seen.Vendor).IsEqualTo("claude");
        await Assert.That((sessionId, cards)).IsEqualTo(("s-host", "a1"));

        rig.Detail = DetailWith("codex");
        rig.Nudge();
        await Until(() => cards == "a2");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_main_without_a_row_yet_reads_as_starting() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Detail = DetailWith("codex");
        var seam = new GroupChatSeam(rig.Session, rig.Directory);
        ChatSessionInfo? seen = null;
        using var _ = seam.Session(new BehaviorSubject<ChatSessionInfo>(Own())).Subscribe(i => seen = i);
        await rig.ReadyAsync();

        await Assert.That(seen!.Status).IsEqualTo(GroupChatSeam.StartingStatus);
        await Assert.That(seen.Vendor).IsEqualTo("codex");

        rig.Directory.Rows.AddOrUpdate(GuestRow("a2", "codex"));
        await Assert.That(seen.Status).IsEqualTo("Running");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task The_group_key_opens_the_group_feed_and_any_other_key_the_own_one() => Run(async () => {
        using var rig = new GroupChatRig();
        var seam = new GroupChatSeam(rig.Session, rig.Directory);
        var ownFeed = new FakePagedFeed();
        var feeds = seam.Feeds(_ => ownFeed, _ => new FakePagedFeed(), v => v, rig.Time, rig.Logged.Add)!;

        using var group = feeds("s-host#group:g1");

        await Assert.That(group).IsTypeOf<GroupTranscriptFeed>();
        await Assert.That(feeds("s-host")).IsSameReferenceAs(ownFeed);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_nudge_rereads_detail_and_entries_once_per_burst() => Run(async () => {
        using var rig = new GroupChatRig();
        await rig.ReadyAsync();
        rig.Client.ClearReceivedCalls();

        rig.Lane.GroupChatChangedSubject.OnNext("g1");
        rig.Time.Advance(TimeSpan.FromMilliseconds(100));
        rig.Lane.GroupChatChangedSubject.OnNext("g1");
        rig.Time.Advance(TimeSpan.FromMilliseconds(100));
        rig.Lane.GroupChatChangedSubject.OnNext("other");
        rig.Lane.GroupChatChangedSubject.OnNext("g1");
        rig.Time.Advance(TimeSpan.FromMilliseconds(249));
        await Assert.That(rig.Client.ReceivedCalls()).IsEmpty();
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        await Until(() => rig.Client.ReceivedCalls().Count() == 2);
        await Task.Delay(50);

        await rig.Client.Received(1).GetAsync("g1", Arg.Any<CancellationToken>());
        await rig.Client.Received(1).EntriesAsync("g1", Arg.Any<string?>(), GroupChatSession.EntryPageSize, Arg.Any<CancellationToken>());
    });

    /// A hub reconnect publishes Connected again under the same epoch, so the edge, not the epoch, re-subscribes.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_reconnect_subscribes_again() => Run(async () => {
        using var rig = new GroupChatRig();
        await rig.ReadyAsync();

        rig.Drop(epoch: 1);
        rig.Connect(epoch: 1);
        await Until(() => rig.Lane.GroupChatSubscribes.Count == 2);
        rig.Connect(epoch: 2);
        await Until(() => rig.Lane.GroupChatSubscribes.Count == 3);

        await Assert.That(rig.Lane.GroupChatSubscribes).IsEquivalentTo(["g1", "g1", "g1"]);
        await rig.Client.Received(3).GetAsync("g1", Arg.Any<CancellationToken>());
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_server_that_starts_offering_group_chat_is_followed() => Run(async () => {
        using var rig = new GroupChatRig { Offered = false };
        _ = rig.Session;
        rig.Connect();
        await Task.Delay(50);
        await Assert.That(rig.Lane.GroupChatSubscribes).IsEmpty();
        await Assert.That(rig.Session.IsAvailable).IsFalse();

        rig.Offered = true;
        rig.Drop();
        rig.Connect();
        await Until(() => rig.Lane.GroupChatSubscribes.Count == 1);
        await Until(() => rig.Session.IsAvailable);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_group_the_viewer_cannot_read_reverts_to_the_own_feed() => Run(async () => {
        using var rig = new GroupChatRig();
        var seam = new GroupChatSeam(rig.Session, rig.Directory);
        ChatSessionInfo? seen = null;
        using var _ = seam.Session(new BehaviorSubject<ChatSessionInfo>(Own())).Subscribe(i => seen = i);
        await rig.ReadyAsync();
        await Assert.That(seen!.FeedKey).IsEqualTo("s-host#group:g1");

        rig.DetailKind = GroupChatCallKind.NotFound;
        rig.Nudge();
        await Until(() => seen!.FeedKey == "s-host");
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_denied_subscription_shows_no_group() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Lane.SubscribeGroupChatHandler = _ => Task.FromResult<(HubCallOutcome, GroupChatDetailDto?)>((HubCallOutcome.Denied("Group chat not found."), null));
        GroupChatState? state = null;
        using var _ = rig.Session.State.Subscribe(s => state = s);
        rig.Connect();
        await Until(() => rig.Lane.GroupChatSubscribes.Count == 1);
        await Task.Delay(50);

        await Assert.That(state).IsNull();
        await rig.Client.DidNotReceiveWithAnyArgs().GetAsync(default!, default);
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Entries_are_paged_until_the_last_page() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Pages.Enqueue(new() { Entries = [Entry("1"), Entry("2")], NextCursor = "2" });
        rig.Pages.Enqueue(new() { Entries = [Entry("3")], NextCursor = null });

        var state = await rig.ReadyAsync();
        await rig.Session.RefreshEntriesAsync(default);

        await Assert.That(state.Entries.Select(e => e.Cursor)).IsEquivalentTo(["1", "2", "3"], CollectionOrdering.Matching);
        await rig.Client.Received(1).EntriesAsync("g1", null, GroupChatSession.EntryPageSize, Arg.Any<CancellationToken>());
        await rig.Client.Received(1).EntriesAsync("g1", "2", GroupChatSession.EntryPageSize, Arg.Any<CancellationToken>());
        await rig.Client.Received(1).EntriesAsync("g1", "3", GroupChatSession.EntryPageSize, Arg.Any<CancellationToken>());
    });

    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task An_own_create_is_adopted_and_disposing_unsubscribes() => Run(async () => {
        var rig = new GroupChatRig(listedGroup: null);
        rig.Session.Adopt("g1");
        rig.Session.Adopt("g2");
        var state = await rig.ReadyAsync();

        await Assert.That(state.Detail.GroupId).IsEqualTo("g1");
        await Assert.That(rig.Lane.GroupChatSubscribes).IsEquivalentTo(["g1"]);
        rig.Dispose();
        await Until(() => rig.Lane.GroupChatUnsubscribes.Count == 1);
        await Assert.That(rig.Lane.GroupChatUnsubscribes).IsEquivalentTo(["g1"]);
    });

    /// A nudge whose reads find nothing new publishes nothing, though every read deserializes fresh arrays.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_reread_with_nothing_new_publishes_no_state() => Run(async () => {
        using var rig = new GroupChatRig();
        await rig.ReadyAsync();
        var published = 0;
        using var _ = rig.Session.State.Subscribe(_ => published++);
        var reads = rig.Client.ReceivedCalls().Count();

        rig.Detail = DetailWith("host");
        rig.Nudge();
        await Until(() => rig.Client.ReceivedCalls().Count() >= reads + 2);
        await Task.Delay(20);
        await Assert.That(published).IsEqualTo(1);

        rig.Detail = DetailWith("host", GroupChatStates.Open, Turn(GroupChatStates.Running));
        rig.Nudge();
        await Until(() => published == 2);
    });

    /// A closed group gives way to a newer open one the row lists, and the session follows that one instead.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_closed_group_gives_way_to_a_newer_one() => Run(async () => {
        using var rig = new GroupChatRig();
        rig.Detail = DetailWith("host", GroupChatStates.Closed);
        await rig.ReadyAsync();
        await Assert.That(rig.Session.GroupId).IsNull();

        rig.Detail = DetailWith("host") with { GroupId = "g2" };
        GroupChatState? latest = null;
        using var _ = rig.Session.State.Subscribe(s => latest = s);
        rig.Row.OnNext(HostRow("g2"));
        await Until(() => latest?.Detail.GroupId == "g2");

        await Assert.That(rig.Session.GroupId).IsEqualTo("g2");
        await Assert.That(rig.Lane.GroupChatSubscribes).IsEquivalentTo(["g1", "g2"], CollectionOrdering.Matching);
        await Until(() => rig.Lane.GroupChatUnsubscribes.Count == 1);
        await Assert.That(rig.Lane.GroupChatUnsubscribes).IsEquivalentTo(["g1"]);
    });

    /// The hub keeps one subscription per connection and group, so only the last workspace following the group lets it go.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task Only_the_last_workspace_following_a_group_unsubscribes() => Run(async () => {
        using var rig = new GroupChatRig();
        using var other = new GroupChatSession(rig.Row, rig.Client, rig.Lane, new GroupChatAvailability(rig.Launch, rig.Lane), rig.Time, rig.Logged.Add);
        await rig.ReadyAsync();
        await Until(() => rig.Lane.GroupChatSubscribes.Count == 2);

        rig.Session.Dispose();
        await Task.Delay(20);
        await Assert.That(rig.Lane.GroupChatUnsubscribes).IsEmpty();

        other.Dispose();
        await Until(() => rig.Lane.GroupChatUnsubscribes.Count == 1);
    });

    /// A reopened workspace's subscribe waits for the closed one's unsubscribe, which could otherwise land after it.
    [Test]
    [NotInParallel("AvaloniaSession")]
    public Task A_reopened_workspace_subscribes_after_the_closed_ones_unsubscribe() => Run(async () => {
        using var rig = new GroupChatRig();
        var unsubscribed = new TaskCompletionSource<HubCallOutcome>();
        rig.Lane.UnsubscribeGroupChatHandler = _ => unsubscribed.Task;
        await rig.ReadyAsync();
        rig.Session.Dispose();
        await Until(() => rig.Lane.GroupChatUnsubscribes.Count == 1);

        using var reopened = new GroupChatSession(rig.Row, rig.Client, rig.Lane, new GroupChatAvailability(rig.Launch, rig.Lane), rig.Time, rig.Logged.Add);
        await Task.Delay(50);
        await Assert.That(rig.Lane.GroupChatSubscribes.Count).IsEqualTo(1);

        unsubscribed.SetResult(HubCallOutcome.Ok);
        await Until(() => rig.Lane.GroupChatSubscribes.Count == 2);
    });

    [Test]
    public async Task Marks_file_under_the_hosts_own_key() {
        await Assert.That(GroupFeedKey.MarksKeyOf("s-host#group:g1")).IsEqualTo("s-host");
        await Assert.That(GroupFeedKey.MarksKeyOf("s-host")).IsEqualTo("s-host");
        await Assert.That(GroupFeedKey.TryParse("s-host#group:g1", out var own, out var group)).IsTrue();
        await Assert.That((own, group)).IsEqualTo(("s-host", "g1"));
    }

    static GroupChatEntryDto Entry(string cursor) => new() { Cursor = cursor, Kind = GroupChatEntryKinds.Message, At = T0, Text = cursor };
}
