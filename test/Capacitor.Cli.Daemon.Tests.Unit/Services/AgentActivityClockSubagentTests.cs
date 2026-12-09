using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Time.Testing;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// The clock's subagent sets: what a report adds or removes, which reports it drops, and that
/// nothing here moves with time alone. Stamps are the hooks' wall clock and are inputs here; the
/// clock reads only its monotonic time.
public class AgentActivityClockSubagentTests {
    static readonly TimeSpan Liveness  = AgentActivityClock.SubagentLiveness;
    static readonly TimeSpan Retention = AgentActivityClock.SubagentStampRetention;
    static readonly TimeSpan Window    = AgentActivityClock.SubagentRestartWindow;

    static long Ms(FakeTimeProvider time) => time.GetUtcNow().ToUnixTimeMilliseconds();

    [Test]
    public async Task Null_before_any_report_and_a_number_after_the_first_of_either_kind() {
        var seen    = new AgentActivityClock(new FakeTimeProvider());
        var stopped = new AgentActivityClock(new FakeTimeProvider());

        await Assert.That(seen.LiveSubagents).IsNull();
        await Assert.That(stopped.LiveSubagents).IsNull();

        await Assert.That(seen.SubagentSeen("a", 1_000)).IsTrue();
        await Assert.That(seen.LiveSubagents).IsEqualTo(1);

        await Assert.That(stopped.SubagentStopped("a", 1_000)).IsTrue();
        await Assert.That(stopped.LiveSubagents).IsEqualTo(0);
    }

    [Test]
    public async Task Seen_refreshed_and_stopped_report_only_the_changes_to_the_live_set() {
        var clock = new AgentActivityClock(new FakeTimeProvider());

        await Assert.That(clock.SubagentSeen("a", 1_000)).IsTrue();
        await Assert.That(clock.SubagentSeen("a", 2_000)).IsFalse();
        await Assert.That(clock.LiveSubagents).IsEqualTo(1);
        await Assert.That(clock.SubagentStopped("a", 3_000)).IsTrue();
        await Assert.That(clock.SubagentStopped("a", 4_000)).IsFalse();
        await Assert.That(clock.LiveSubagents).IsEqualTo(0);
    }

    [Test]
    public async Task A_live_report_stamped_before_the_latest_applied_one_is_dropped_and_so_is_such_a_stop() {
        var clock = new AgentActivityClock(new FakeTimeProvider());

        clock.SubagentSeen("a", 1_000);
        clock.SubagentStopped("a", 3_000);
        await Assert.That(clock.SubagentSeen("a", 2_000)).IsFalse();
        await Assert.That(clock.LiveSubagents).IsEqualTo(0);

        clock.SubagentSeen("b", 5_000);
        await Assert.That(clock.SubagentStopped("b", 4_000)).IsFalse();
        await Assert.That(clock.LiveSubagents).IsEqualTo(1);
    }

    [Test]
    public async Task A_start_stamped_within_the_window_after_its_stop_is_ignored_and_a_later_one_counts_again() {
        var clock         = new AgentActivityClock(new FakeTimeProvider());
        const long stopAt = 10_000L;
        var window        = (long) Window.TotalMilliseconds;

        await Assert.That(clock.SubagentStopped("a", stopAt)).IsTrue();
        await Assert.That(clock.SubagentSeen("a", stopAt + window)).IsFalse();
        await Assert.That(clock.LiveSubagents).IsEqualTo(0);
        await Assert.That(clock.SubagentSeen("a", stopAt + window + 1)).IsTrue();
        await Assert.That(clock.LiveSubagents).IsEqualTo(1);
    }

    [Test]
    public async Task A_duplicate_stop_does_not_move_the_window() {
        var clock = new AgentActivityClock(new FakeTimeProvider());

        clock.SubagentSeen("a", 1_000);
        clock.SubagentStopped("a", 10_000);
        await Assert.That(clock.SubagentStopped("a", 40_000)).IsFalse();
        await Assert.That(clock.SubagentSeen("a", 45_000)).IsTrue();
        await Assert.That(clock.LiveSubagents).IsEqualTo(1);
    }

    /// The bridge stamps a report that carries no sent_at with its arrival time, so such reports
    /// reach the clock in arrival order.
    [Test]
    public async Task A_report_stamped_on_arrival_is_ordered_by_its_arrival() {
        var time  = new FakeTimeProvider();
        var clock = new AgentActivityClock(time);

        clock.SubagentSeen("a", Ms(time));
        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(clock.SubagentStopped("a", Ms(time))).IsTrue();
        time.Advance(Window + TimeSpan.FromSeconds(1));
        await Assert.That(clock.SubagentSeen("a", Ms(time))).IsTrue();
        await Assert.That(clock.LiveSubagents).IsEqualTo(1);
    }

    [Test]
    public async Task After_a_backward_wall_clock_step_the_resumed_id_is_rejected_until_the_stops_stamp_expires() {
        var time          = new FakeTimeProvider();
        var clock         = new AgentActivityClock(time);
        const long stopAt = 1_000_000L;
        clock.SubagentSeen("a", stopAt - 1_000);
        clock.SubagentStopped("a", stopAt);
        var steppedBack = stopAt - (long) TimeSpan.FromMinutes(11).TotalMilliseconds;

        await Assert.That(clock.SubagentSeen("a", steppedBack)).IsFalse();
        time.Advance(Retention - TimeSpan.FromSeconds(1));
        await Assert.That(clock.SubagentSeen("a", steppedBack + 1_000)).IsFalse();
        await Assert.That(clock.LiveSubagents).IsEqualTo(0);

        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(clock.SubagentSeen("a", steppedBack + 2_000)).IsTrue();
        await Assert.That(clock.LiveSubagents).IsEqualTo(1);
    }

    [Test]
    public async Task The_count_does_not_move_with_time_alone() {
        var time  = new FakeTimeProvider();
        var clock = new AgentActivityClock(time);
        clock.SubagentSeen("a", Ms(time));

        time.Advance(Liveness + TimeSpan.FromMinutes(1));

        await Assert.That(clock.LiveSubagents).IsEqualTo(1);
    }

    [Test]
    public async Task Take_retires_each_aged_id_exactly_once_and_returns_the_time_to_the_oldest_survivor() {
        var time  = new FakeTimeProvider();
        var clock = new AgentActivityClock(time);
        clock.SubagentSeen("a", Ms(time));
        time.Advance(TimeSpan.FromMinutes(1));
        clock.SubagentSeen("b", Ms(time));
        time.Advance(Liveness - TimeSpan.FromMinutes(1));

        var first = clock.TakeSubagentExpiries();
        await Assert.That(first.RetiredAny).IsTrue();
        await Assert.That(first.NextDue).IsEqualTo(TimeSpan.FromMinutes(1));
        await Assert.That(clock.LiveSubagents).IsEqualTo(1);

        var again = clock.TakeSubagentExpiries();
        await Assert.That(again.RetiredAny).IsFalse();
        await Assert.That(again.NextDue).IsEqualTo(TimeSpan.FromMinutes(1));

        time.Advance(TimeSpan.FromMinutes(1));
        var last = clock.TakeSubagentExpiries();
        await Assert.That(last.RetiredAny).IsTrue();
        await Assert.That(last.NextDue).IsNull();
        await Assert.That(clock.LiveSubagents).IsEqualTo(0);
        await Assert.That(clock.TakeSubagentExpiries()).IsEqualTo(new SubagentExpiry(false, null));
    }

    [Test]
    public async Task A_heartbeat_renews_an_ids_deadline() {
        var time  = new FakeTimeProvider();
        var clock = new AgentActivityClock(time);
        clock.SubagentSeen("a", Ms(time));
        time.Advance(TimeSpan.FromMinutes(9));

        await Assert.That(clock.SubagentSeen("a", Ms(time))).IsFalse();
        await Assert.That(clock.TakeSubagentExpiries().NextDue).IsEqualTo(Liveness);

        time.Advance(TimeSpan.FromMinutes(9));
        var expiry = clock.TakeSubagentExpiries();
        await Assert.That(expiry.RetiredAny).IsFalse();
        await Assert.That(expiry.NextDue).IsEqualTo(TimeSpan.FromMinutes(1));
    }

    [Test]
    public async Task A_heartbeat_for_an_aged_id_not_yet_retired_keeps_it_counted_and_reports_no_change() {
        var time  = new FakeTimeProvider();
        var clock = new AgentActivityClock(time);
        clock.SubagentSeen("a", Ms(time));
        time.Advance(Liveness + TimeSpan.FromMinutes(1));

        await Assert.That(clock.SubagentSeen("a", Ms(time))).IsFalse();
        await Assert.That(clock.LiveSubagents).IsEqualTo(1);
        var expiry = clock.TakeSubagentExpiries();
        await Assert.That(expiry.RetiredAny).IsFalse();
        await Assert.That(expiry.NextDue).IsEqualTo(Liveness);
    }

    [Test]
    public async Task A_stop_for_an_aged_id_not_yet_retired_removes_it_and_reports_the_change() {
        var time  = new FakeTimeProvider();
        var clock = new AgentActivityClock(time);
        clock.SubagentSeen("a", Ms(time));
        time.Advance(Liveness + TimeSpan.FromMinutes(1));

        await Assert.That(clock.SubagentStopped("a", Ms(time))).IsTrue();
        await Assert.That(clock.LiveSubagents).IsEqualTo(0);
        await Assert.That(clock.TakeSubagentExpiries()).IsEqualTo(new SubagentExpiry(false, null));
    }

    /// <summary>Hooks are a child's only sign of life, so one inside a long tool call ages out while it runs. The
    /// count may drop it, but a decision to kill the agent must not read that as finished.</summary>
    [Test]
    public async Task A_child_retired_for_age_stays_in_flight_until_its_stop_arrives() {
        var time  = new FakeTimeProvider();
        var clock = new AgentActivityClock(time);
        clock.SetAwaitingInput(true);
        clock.SubagentSeen("a", Ms(time));

        time.Advance(Liveness);
        await Assert.That(clock.TakeSubagentExpiries().RetiredAny).IsTrue();

        await Assert.That(clock.LiveSubagents).IsEqualTo(0);
        await Assert.That(clock.NothingInFlight).IsFalse();

        clock.SubagentStopped("a", Ms(time));

        await Assert.That(clock.NothingInFlight).IsTrue();
    }

    [Test]
    public async Task A_retired_child_that_reports_again_is_settled_by_its_next_stop() {
        var time  = new FakeTimeProvider();
        var clock = new AgentActivityClock(time);
        clock.SetAwaitingInput(true);
        clock.SubagentSeen("a", Ms(time));
        time.Advance(Liveness);
        clock.TakeSubagentExpiries();

        time.Advance(TimeSpan.FromSeconds(1));
        clock.SubagentSeen("a", Ms(time));
        time.Advance(TimeSpan.FromSeconds(1));
        clock.SubagentStopped("a", Ms(time));

        await Assert.That(clock.NothingInFlight).IsTrue();
    }

    /// <summary>The retired record is gone, so only the mark can tell the stop of an earlier run from this one's.</summary>
    [Test]
    public async Task An_overtaken_stop_leaves_a_later_retired_run_in_flight() {
        var time  = new FakeTimeProvider();
        var clock = new AgentActivityClock(time);
        clock.SetAwaitingInput(true);
        clock.SubagentSeen("a", 1_000);
        time.Advance(Liveness);
        clock.TakeSubagentExpiries();
        clock.SubagentSeen("a", 5_000);
        time.Advance(Liveness);
        clock.TakeSubagentExpiries();

        clock.SubagentStopped("a", 3_000);

        await Assert.That(clock.NothingInFlight).IsFalse();

        clock.SubagentStopped("a", 6_000);

        await Assert.That(clock.NothingInFlight).IsTrue();
    }

    [Test]
    public async Task The_parent_waiting_while_a_child_keeps_reporting_stays_waiting_with_the_child_counted() {
        var time  = new FakeTimeProvider();
        var clock = new AgentActivityClock(time);
        clock.SetAwaitingInput(true);

        clock.SubagentSeen("child", Ms(time));
        time.Advance(TimeSpan.FromSeconds(30));
        clock.SubagentSeen("child", Ms(time));

        await Assert.That(clock.AwaitingInput).IsTrue();
        await Assert.That(clock.LiveSubagents).IsEqualTo(1);
    }

    [Test]
    public async Task Subagent_reports_leave_the_wait_generation_the_seq_and_the_idle_time_alone() {
        var time  = new FakeTimeProvider();
        var clock = new AgentActivityClock(time);
        clock.SetAwaitingInput(true);
        time.Advance(TimeSpan.FromSeconds(5));
        var (generation, seq, idle) = (clock.WaitGeneration, clock.ActivitySeq, clock.IdleForMs);

        clock.SubagentSeen("a", Ms(time));
        clock.SubagentStopped("a", Ms(time) + 1);
        clock.TakeSubagentExpiries();

        await Assert.That(clock.WaitGeneration).IsEqualTo(generation);
        await Assert.That(clock.ActivitySeq).IsEqualTo(seq);
        await Assert.That(clock.IdleForMs).IsEqualTo(idle);
        await Assert.That(clock.AwaitingInput).IsTrue();
    }

    [Test]
    public async Task No_input_or_turn_signal_alters_the_subagent_sets() {
        var time  = new FakeTimeProvider();
        var clock = new AgentActivityClock(time);
        clock.SubagentSeen("a", Ms(time));
        clock.SetAwaitingInput(true);
        var sampled = clock.WaitGeneration;
        clock.SetAwaitingInput(true);

        clock.ClearAwaitingInputSince(sampled);
        await Assert.That(clock.AwaitingInput).IsTrue();
        await Assert.That(clock.LiveSubagents).IsEqualTo(1);

        clock.ClearAwaitingInputSince(clock.WaitGeneration);
        clock.SetTurnInFlight(true);
        clock.SetTurnInFlight(false);
        await Assert.That(clock.AwaitingInput).IsTrue();
        await Assert.That(clock.LiveSubagents).IsEqualTo(1);
    }

    /// A Codex child's work holds a stop off the agent without moving its wait or attesting a turn, and the agent's own
    /// turn end releases it; a change to the hold the wait does not announce is announced as a settle.
    [Test]
    public async Task Uncounted_subagent_work_holds_a_stop_off_a_waiting_agent_until_its_own_turn_ends() {
        var clock   = new AgentActivityClock(new FakeTimeProvider());
        var settles = 0;
        clock.SetAwaitingInput(true);
        clock.OnSubagentsSettledChanged = () => settles++;

        clock.NoteUncountedSubagentWork();
        await Assert.That(clock.AwaitingInput).IsTrue();
        await Assert.That(clock.TurnAttestations).IsEqualTo(0UL);
        await Assert.That(clock.NothingInFlight).IsFalse();

        clock.SetAwaitingInput(true);
        await Assert.That(clock.NothingInFlight).IsTrue();
        await Assert.That(settles).IsEqualTo(2);
    }

    [Test]
    public async Task A_runtime_attested_turn_end_releases_the_hold_of_uncounted_subagent_work() {
        var clock = new AgentActivityClock(new FakeTimeProvider());
        clock.SetTurnInFlight(true);
        clock.NoteUncountedSubagentWork();

        clock.SetTurnInFlight(false);

        await Assert.That(clock.NothingInFlight).IsTrue();
    }
}
