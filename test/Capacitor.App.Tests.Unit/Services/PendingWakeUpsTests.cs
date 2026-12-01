using ReactiveUnit = System.Reactive.Unit;
using System.Reactive.Subjects;
using Capacitor.App.Services;
using Capacitor.Cli.Core.WakeUps;
using DynamicData;

namespace Capacitor.App.Tests.Unit.Services;

/// The store reads a hosted agent's wake-ups only when something can have changed: the row appearing, a turn ending, a
/// fire time, the settle after it, an overdue cadence, a sign-in, or a caller's refresh.
public class PendingWakeUpsTests {
    static readonly RepoIdentity Repo = new("path:/repo", "repo");

    sealed record Rig(FakeAgentDirectory Directory, FakeWakeUpSource Source, ArmedTimeProvider Time, Subject<ReactiveUnit> SignIn, PendingWakeUps Store) : IDisposable {
        public DateTimeOffset In(TimeSpan delay) => Time.GetUtcNow() + delay;

        public void Dispose() {
            Store.Dispose();
            Directory.Dispose();
            SignIn.Dispose();
        }
    }

    static Rig Build() {
        var directory = new FakeAgentDirectory();
        var source = new FakeWakeUpSource();
        var time = new ArmedTimeProvider();
        var signIn = new Subject<ReactiveUnit>();
        return new(directory, source, time, signIn, new PendingWakeUps(directory, source, time, signIn));
    }

    static AgentRow Row(string id, string sessionId) => AgentRow.FromLocal(
        new(id, "agent", "claude", "/repo", "Running", null, null, null, DateTime.UtcNow, null, null, SessionId: sessionId), Repo) with { AwaitingInput = false };

    static AgentRow RemoteRow(string id, string sessionId, bool? ownerIsViewer = true) =>
        Row(id, sessionId) with { Key = $"remote:{id}", Origin = AgentOrigin.Remote, OwnerIsViewer = ownerIsViewer, AwaitingInput = null };

    static Task WaitUntilAsync(Func<bool> condition, string what) => WorkspaceFixtures.WaitUntilAsync(condition, what: what);

    /// Lets anything scheduled settle, so a read that should not happen would have happened by now.
    static Task Quiet() => Task.Delay(50);

    [Test]
    public async Task A_readable_session_is_read_once_when_it_appears() {
        using var rig = Build();
        rig.Source.Answer(FakeWakeUpSource.Listing(("pending", rig.In(TimeSpan.FromMinutes(5)), "Read CI")));

        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));

        await WaitUntilAsync(() => rig.Store.Current.ContainsKey("s1"), "the listing");
        await Assert.That(rig.Source.Reads).IsEquivalentTo(new[] { "s1" });
        await Assert.That(rig.Store.Current["s1"].Next.Prompt).IsEqualTo("Read CI");
        await Assert.That(rig.Store.Current["s1"].ReadAt).IsEqualTo(rig.Time.GetUtcNow());
    }

    [Test]
    public async Task Only_pending_and_claimed_wake_ups_are_kept() {
        using var rig = Build();
        rig.Source.Answer(FakeWakeUpSource.Listing(
            ("pending", rig.In(TimeSpan.FromMinutes(9)), "later"),
            ("claimed", rig.In(TimeSpan.FromMinutes(1)), "sooner"),
            ("sent", rig.In(TimeSpan.FromMinutes(2)), "sent"),
            ("cancelled", rig.In(TimeSpan.FromMinutes(3)), "cancelled")));

        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));

        await WaitUntilAsync(() => rig.Store.Current.ContainsKey("s1"), "the listing");
        var items = rig.Store.Current["s1"].Items;
        await Assert.That(items.Select(i => i.Prompt)).IsEquivalentTo(new[] { "sooner", "later" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(items[0].Claimed).IsTrue();
        await Assert.That(items[1].Claimed).IsFalse();
        await Assert.That(items[1].WakeUpId).IsEqualTo(FakeWakeUpSource.IdAt(0));
    }

    [Test]
    public async Task A_session_with_no_open_wake_up_is_absent() {
        using var rig = Build();
        rig.Source.Answer(FakeWakeUpSource.Listing(("confirmed", rig.In(TimeSpan.FromMinutes(-5)), "done")));

        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));

        await WaitUntilAsync(() => rig.Source.Reads.Count == 1, "the read");
        await Quiet();
        await Assert.That(rig.Store.Current.ContainsKey("s1")).IsFalse();
    }

    [Test]
    public async Task A_turn_end_reads_again() {
        using var rig = Build();
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        rig.Directory.Rows.AddOrUpdate(RemoteRow("a2", "s2"));
        await WaitUntilAsync(() => rig.Source.Reads.Count == 2, "the first reads");

        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1") with { AwaitingInput = true });
        await WaitUntilAsync(() => rig.Source.Reads.Count == 3, "the local turn end");
        rig.Directory.Rows.AddOrUpdate(RemoteRow("a2", "s2") with { Status = "Idle" });
        await WaitUntilAsync(() => rig.Source.Reads.Count == 4, "the remote turn end");

        await Assert.That(rig.Source.Reads.Skip(2)).IsEquivalentTo(new[] { "s1", "s2" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Unchanged_row_updates_do_not_read() {
        using var rig = Build();
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        await WaitUntilAsync(() => rig.Source.Reads.Count == 1, "the first read");

        for (var i = 0; i < 10; i++) rig.Directory.Rows.AddOrUpdate(Row("a1", "s1") with { Title = $"title {i}" });
        // A turn that starts is no turn end.
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1") with { AwaitingInput = false });
        await Quiet();

        await Assert.That(rig.Source.Reads.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("attached")]
    [Arguments("terminal-status")]
    [Arguments("remote-unowned")]
    [Arguments("local-off-app-server")]
    [Arguments("server-row")]
    public async Task Unreadable_rows_are_never_read(string kind) {
        using var rig = Build();
        var row = kind switch {
            "attached"             => Row("a1", "s1") with { Kind = AgentKinds.Attached },
            "terminal-status"      => Row("a1", "s1") with { Status = "Completed" },
            "remote-unowned"       => RemoteRow("a1", "s1", ownerIsViewer: null),
            "local-off-app-server" => Row("a1", "s1"),
            _                      => Row("a1", "s1") with { Key = "server:s1", Origin = AgentOrigin.Server, OwnerIsViewer = true },
        };
        if (kind == "local-off-app-server") rig.Directory.LocalOnAppServer.OnNext(false);

        rig.Directory.Rows.AddOrUpdate(row);
        rig.Store.Refresh("s1");
        await Quiet();

        await Assert.That(rig.Source.Reads).IsEmpty();
    }

    [Test]
    public async Task The_fire_time_and_the_settle_delay_each_read() {
        using var rig = Build();
        rig.Source.Answer(FakeWakeUpSource.Listing(("pending", rig.In(TimeSpan.FromMinutes(5)), "Read CI")));
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        await WaitUntilAsync(() => rig.Store.Current.ContainsKey("s1"), "the listing");

        rig.Time.Advance(TimeSpan.FromMinutes(5));
        await WaitUntilAsync(() => rig.Source.Reads.Count == 2, "the fire-time read");
        rig.Time.Advance(PendingWakeUps.SettleDelay);
        await WaitUntilAsync(() => rig.Source.Reads.Count == 3, "the settle read");
    }

    [Test]
    public async Task An_overdue_wake_up_is_read_every_minute_until_it_settles() {
        using var rig = Build();
        var fireAt = rig.In(TimeSpan.FromMinutes(1));
        rig.Source.Answer(FakeWakeUpSource.Listing(("pending", fireAt, "Read CI")));
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        await WaitUntilAsync(() => rig.Store.Current.ContainsKey("s1"), "the listing");
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await WaitUntilAsync(() => rig.Source.Reads.Count == 2, "the fire-time read");
        rig.Time.Advance(PendingWakeUps.SettleDelay);
        await WaitUntilAsync(() => rig.Source.Reads.Count == 3, "the settle read");

        rig.Time.Advance(PendingWakeUps.OverdueEvery);
        await WaitUntilAsync(() => rig.Source.Reads.Count == 4, "the first overdue read");
        rig.Time.Advance(PendingWakeUps.OverdueEvery);
        await WaitUntilAsync(() => rig.Source.Reads.Count == 5, "the second overdue read");

        rig.Source.Answer(FakeWakeUpSource.Listing(("confirmed", fireAt, "Read CI")));
        rig.Time.Advance(PendingWakeUps.OverdueEvery);
        await WaitUntilAsync(() => !rig.Store.Current.ContainsKey("s1"), "the settled wake-up gone");
        rig.Time.Advance(TimeSpan.FromMinutes(5));
        await Quiet();
        await Assert.That(rig.Source.Reads.Count).IsEqualTo(6);
    }

    [Test]
    public async Task A_fire_time_missed_while_asleep_reads_on_the_next_drain() {
        using var rig = Build();
        rig.Source.Answer(FakeWakeUpSource.Listing(("pending", rig.In(TimeSpan.FromMinutes(5)), "Read CI")));
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        await WaitUntilAsync(() => rig.Store.Current.ContainsKey("s1"), "the listing");

        rig.Time.Advance(TimeSpan.FromHours(2));

        await WaitUntilAsync(() => rig.Source.Reads.Count >= 2, "the read after the sleep");
        await Assert.That(rig.Store.Current.ContainsKey("s1")).IsTrue();
    }

    [Test]
    public async Task Unconfirmed_items_expire_an_hour_after_their_fire_time() {
        using var rig = Build();
        var fireAt = rig.In(TimeSpan.FromMinutes(5));
        rig.Source.Answer(FakeWakeUpSource.Listing(("pending", fireAt, "Read CI")));
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        await WaitUntilAsync(() => rig.Store.Current.ContainsKey("s1"), "the listing");
        rig.Source.Answer(SessionWakeUpsRead.Of(SessionWakeUpsReadKind.Unreachable));

        rig.Time.Advance(TimeSpan.FromMinutes(5) + PendingWakeUps.UnconfirmedExpiry - TimeSpan.FromSeconds(1));
        await Quiet();
        await Assert.That(rig.Store.Current.ContainsKey("s1")).IsTrue();
        rig.Time.Advance(TimeSpan.FromSeconds(1));

        await WaitUntilAsync(() => !rig.Store.Current.ContainsKey("s1"), "the expired wake-up gone");
    }

    [Test]
    public async Task A_refusal_clears_and_the_next_trigger_reads_again() {
        using var rig = Build();
        rig.Source.Answer(FakeWakeUpSource.Listing(("pending", rig.In(TimeSpan.FromMinutes(5)), "Read CI")));
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        await WaitUntilAsync(() => rig.Store.Current.ContainsKey("s1"), "the listing");

        rig.Source.Answer(SessionWakeUpsRead.Of(SessionWakeUpsReadKind.Refused));
        rig.Store.Refresh("s1");
        await WaitUntilAsync(() => !rig.Store.Current.ContainsKey("s1"), "the refusal");

        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1") with { AwaitingInput = true });
        await WaitUntilAsync(() => rig.Source.Reads.Count == 3, "the turn-end read");
    }

    [Test]
    public async Task Unsupported_stops_every_read_until_sign_in() {
        using var rig = Build();
        rig.Source.Answer(SessionWakeUpsRead.Of(SessionWakeUpsReadKind.Unsupported));
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        await WaitUntilAsync(() => rig.Source.Reads.Count == 1, "the first read");

        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1") with { AwaitingInput = true });
        rig.Directory.Rows.AddOrUpdate(Row("a2", "s2"));
        rig.Store.Refresh("s1");
        await Quiet();
        await Assert.That(rig.Source.Reads.Count).IsEqualTo(1);

        rig.Source.Answer(FakeWakeUpSource.Listing(("pending", rig.In(TimeSpan.FromMinutes(5)), "Read CI")));
        rig.SignIn.OnNext(ReactiveUnit.Default);
        await WaitUntilAsync(() => rig.Store.Current.ContainsKey("s1") && rig.Store.Current.ContainsKey("s2"), "both read after sign-in");
    }

    /// A signed-out read can come from a token refresh that failed for want of a network, so it clears what the old
    /// credential read and tries again later rather than going dark until the next in-app sign-in.
    [Test]
    public async Task A_signed_out_read_clears_everything_and_retries_later() {
        using var rig = Build();
        rig.Source.Answer(FakeWakeUpSource.Listing(("pending", rig.In(TimeSpan.FromMinutes(30)), "Read CI")));
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        rig.Directory.Rows.AddOrUpdate(Row("a2", "s2"));
        await WaitUntilAsync(() => rig.Store.Current.Count == 2, "both listings");

        rig.Source.Answer(SessionWakeUpsRead.Of(SessionWakeUpsReadKind.SignedOut));
        rig.Store.Refresh("s1");
        await WaitUntilAsync(() => rig.Store.Current.Count == 0, "everything cleared");

        rig.Source.Answer(FakeWakeUpSource.Listing(("pending", rig.In(TimeSpan.FromMinutes(30)), "Read CI")));
        rig.Time.Advance(PendingWakeUps.OverdueEvery);
        await WaitUntilAsync(() => rig.Store.Current.Count == 2, "both read again once the credential works");
    }

    /// The app can start before the network is up; a session idling on a wake-up has no turn end to wait for.
    [Test]
    public async Task A_failed_first_read_is_retried_with_backoff() {
        using var rig = Build();
        rig.Source.Answer(SessionWakeUpsRead.Of(SessionWakeUpsReadKind.Unreachable));
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        await WaitUntilAsync(() => rig.Source.Reads.Count == 1, "the failed first read");

        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await WaitUntilAsync(() => rig.Source.Reads.Count == 2, "the first retry");
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await Quiet();
        await Assert.That(rig.Source.Reads.Count).IsEqualTo(2);

        rig.Source.Answer(FakeWakeUpSource.Listing(("pending", rig.In(TimeSpan.FromMinutes(30)), "Read CI")));
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await WaitUntilAsync(() => rig.Store.Current.ContainsKey("s1"), "the retry after the back-off");
        await Assert.That(rig.Source.Reads.Count).IsEqualTo(3);
    }

    /// A held overdue wake-up would otherwise read every minute through an outage.
    [Test]
    public async Task Failed_reads_back_off_while_an_overdue_wake_up_is_held() {
        using var rig = Build();
        var fireAt = rig.In(TimeSpan.FromMinutes(1));
        rig.Source.Answer(FakeWakeUpSource.Listing(("pending", fireAt, "Read CI")));
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        await WaitUntilAsync(() => rig.Store.Current.ContainsKey("s1"), "the listing");
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await WaitUntilAsync(() => rig.Source.Reads.Count == 2, "the fire-time read");
        rig.Time.Advance(PendingWakeUps.SettleDelay);
        await WaitUntilAsync(() => rig.Source.Reads.Count == 3, "the settle read");

        rig.Source.Answer(SessionWakeUpsRead.Of(SessionWakeUpsReadKind.Unreachable));
        rig.Time.Advance(PendingWakeUps.OverdueEvery);
        await WaitUntilAsync(() => rig.Source.Reads.Count == 4, "the first failed read");
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await WaitUntilAsync(() => rig.Source.Reads.Count == 5, "the first retry");

        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await Quiet();
        await Assert.That(rig.Source.Reads.Count).IsEqualTo(5);
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await WaitUntilAsync(() => rig.Source.Reads.Count == 6, "the retry after the back-off");
    }

    /// Minting the read's token can throw, and an idle session has no other trigger to read it again.
    [Test]
    public async Task A_read_that_throws_is_retried() {
        using var rig = Build();
        rig.Source.Respond = (_, _) => Task.FromException<SessionWakeUpsRead>(new IOException("no token"));
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        await WaitUntilAsync(() => rig.Source.Reads.Count == 1, "the failed first read");

        rig.Source.Answer(FakeWakeUpSource.Listing(("pending", rig.In(TimeSpan.FromMinutes(30)), "Read CI")));
        rig.Time.Advance(PendingWakeUps.OverdueEvery);
        await WaitUntilAsync(() => rig.Store.Current.ContainsKey("s1"), "the retry");
    }

    /// The server answered at some point after the read went out, so only a read sent after the expiry confirms the
    /// wake-up past it.
    [Test]
    public async Task A_listing_requested_before_the_expiry_does_not_confirm_past_it() {
        using var rig = Build();
        var fireAt = rig.In(TimeSpan.FromMinutes(1));
        var expires = fireAt + PendingWakeUps.UnconfirmedExpiry;
        rig.Source.Answer(FakeWakeUpSource.Listing(("pending", fireAt, "Read CI")));
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        await WaitUntilAsync(() => rig.Store.Current.ContainsKey("s1"), "the listing");
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await WaitUntilAsync(() => rig.Source.Reads.Count == 2, "the fire-time read");
        rig.Time.Advance(PendingWakeUps.SettleDelay);
        await WaitUntilAsync(() => rig.Source.Reads.Count == 3, "the settle read");

        var gate = new TaskCompletionSource<SessionWakeUpsRead>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Source.Respond = (_, ct) => gate.Task.WaitAsync(ct);
        rig.Time.Advance(expires - TimeSpan.FromSeconds(10) - rig.Time.GetUtcNow());
        await WaitUntilAsync(() => rig.Source.Reads.Count == 4, "the read sent before the expiry");
        rig.Time.Advance(TimeSpan.FromSeconds(20));
        rig.Source.Answer(SessionWakeUpsRead.Of(SessionWakeUpsReadKind.Unreachable));
        gate.SetResult(FakeWakeUpSource.Listing(("pending", fireAt, "Read CI")));

        await WaitUntilAsync(() => !rig.Store.Current.ContainsKey("s1"), "the wake-up gone after the next attempt");
    }

    /// The store reads nothing more once halted, so a listing restored then would stay until a sign-in.
    [Test]
    public async Task A_read_in_flight_when_reads_halt_restores_nothing() {
        using var rig = Build();
        var gate = new TaskCompletionSource<SessionWakeUpsRead>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Source.Respond = (session, ct) => session == "s2"
            ? gate.Task.WaitAsync(ct)
            : Task.FromResult(SessionWakeUpsRead.Of(SessionWakeUpsReadKind.Unsupported));
        rig.Directory.Rows.AddOrUpdate(Row("a2", "s2"));
        await WaitUntilAsync(() => rig.Source.Reads.Count == 1, "the read in flight");
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        await WaitUntilAsync(() => rig.Source.Reads.Count == 2, "the unsupported read");

        gate.SetResult(FakeWakeUpSource.Listing(("pending", rig.In(TimeSpan.FromMinutes(5)), "Read CI")));
        await Quiet();

        await Assert.That(rig.Store.Current.Count).IsEqualTo(0);
    }

    /// A system timer counts no time the machine spends asleep, so the store never waits on one for hours: a wait
    /// armed for a fire time two hours out would fire two hours late after a sleep.
    [Test]
    public async Task A_held_listing_never_waits_longer_than_the_wake_cap() {
        using var rig = Build();
        rig.Source.Answer(FakeWakeUpSource.Listing(("pending", rig.In(TimeSpan.FromHours(2)), "Read CI")));
        var mark = rig.Time.Armed;

        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        await WaitUntilAsync(() => rig.Store.Current.ContainsKey("s1"), "the listing");

        await Assert.That(rig.Time.ArmedSince(mark, PendingWakeUps.WakeCap)).IsTrue();
        await Assert.That(rig.Time.ArmedSince(mark, TimeSpan.FromHours(2))).IsFalse();
        rig.Time.Advance(PendingWakeUps.WakeCap);
        await Quiet();
        await Assert.That(rig.Source.Reads.Count).IsEqualTo(1);
    }

    [Test]
    public async Task An_overdue_wake_up_expires_while_the_server_stays_unreachable() {
        using var rig = Build();
        var fireAt = rig.In(TimeSpan.FromMinutes(1));
        rig.Source.Answer(FakeWakeUpSource.Listing(("pending", fireAt, "Read CI")));
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        await WaitUntilAsync(() => rig.Store.Current.ContainsKey("s1"), "the listing");
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        rig.Time.Advance(PendingWakeUps.SettleDelay);
        await WaitUntilAsync(() => rig.Source.Reads.Count == 3, "the settle read that saw it overdue");
        await Assert.That(rig.Store.Current["s1"].PhaseOf(rig.Store.Current["s1"].Next, rig.Time.GetUtcNow())).IsEqualTo(WakeUpPhase.Overdue);

        rig.Source.Answer(SessionWakeUpsRead.Of(SessionWakeUpsReadKind.Unreachable));
        rig.Time.Advance(fireAt + PendingWakeUps.UnconfirmedExpiry - rig.Time.GetUtcNow());

        await WaitUntilAsync(() => !rig.Store.Current.ContainsKey("s1"), "the overdue wake-up gone");
    }

    [Test]
    public async Task Unreachable_keeps_the_last_listing() {
        using var rig = Build();
        rig.Source.Answer(FakeWakeUpSource.Listing(("pending", rig.In(TimeSpan.FromMinutes(5)), "Read CI")));
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        await WaitUntilAsync(() => rig.Store.Current.ContainsKey("s1"), "the listing");
        var before = rig.Store.Current["s1"];

        rig.Source.Answer(SessionWakeUpsRead.Of(SessionWakeUpsReadKind.Unreachable));
        rig.Store.Refresh("s1");
        await WaitUntilAsync(() => rig.Source.Reads.Count == 2, "the failed read");
        await Quiet();

        await Assert.That(rig.Store.Current["s1"]).IsSameReferenceAs(before);
    }

    [Test]
    public async Task A_trigger_during_a_read_queues_one_follow_up() {
        using var rig = Build();
        var gate = new TaskCompletionSource<SessionWakeUpsRead>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Source.Respond = (_, ct) => gate.Task.WaitAsync(ct);
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        await WaitUntilAsync(() => rig.Source.Reads.Count == 1, "the first read");

        rig.Store.Refresh("s1");
        rig.Store.Refresh("s1");
        rig.Store.Refresh("s1");
        rig.Source.Answer(FakeWakeUpSource.Listing());
        gate.SetResult(FakeWakeUpSource.Listing());

        await WaitUntilAsync(() => rig.Source.Reads.Count == 2, "the follow-up");
        await Quiet();
        await Assert.That(rig.Source.Reads.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_removed_row_drops_its_entry_and_its_timers() {
        using var rig = Build();
        rig.Source.Answer(FakeWakeUpSource.Listing(("pending", rig.In(TimeSpan.FromMinutes(5)), "Read CI")));
        rig.Directory.Rows.AddOrUpdate(Row("a1", "s1"));
        await WaitUntilAsync(() => rig.Store.Current.ContainsKey("s1"), "the listing");

        rig.Directory.Rows.RemoveKey("local:a1");
        await WaitUntilAsync(() => !rig.Store.Current.ContainsKey("s1"), "the entry dropped");
        rig.Time.Advance(TimeSpan.FromMinutes(10));
        await Quiet();

        await Assert.That(rig.Source.Reads.Count).IsEqualTo(1);
    }

    [Test]
    public async Task PhaseOf_reads_upcoming_waking_and_overdue() {
        var now = new DateTimeOffset(2026, 12, 1, 13, 0, 0, TimeSpan.Zero);
        var pending = new PendingWakeUp(Guid.NewGuid(), now, "p", Claimed: false);
        var claimed = pending with { Claimed = true };
        var readBeforeSettle = new SessionWakeUps([pending], now + TimeSpan.FromSeconds(10));
        var readAfterSettle  = new SessionWakeUps([pending], now + PendingWakeUps.SettleDelay);

        await Assert.That(readBeforeSettle.PhaseOf(pending, now - TimeSpan.FromSeconds(1))).IsEqualTo(WakeUpPhase.Upcoming);
        await Assert.That(readBeforeSettle.PhaseOf(pending, now)).IsEqualTo(WakeUpPhase.WakingUp);
        await Assert.That(readAfterSettle.PhaseOf(pending, now + TimeSpan.FromMinutes(5))).IsEqualTo(WakeUpPhase.Overdue);
        await Assert.That(readAfterSettle.PhaseOf(claimed, now + TimeSpan.FromMinutes(5))).IsEqualTo(WakeUpPhase.WakingUp);
    }
}
