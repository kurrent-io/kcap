using Capacitor.App.ViewModels;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;

namespace Capacitor.App.Tests.Unit.ViewModels;

/// The shared session verdict: who counts as working, and the one status word every surface shows.
public class SessionStatusDotsTests {
    /// Working is not a foreground turn on its own; it takes the daemon's attestation, and a
    /// pending card outranks both.
    [Test]
    [Arguments(false, true, false, true)]
    [Arguments(false, false, false, false)]
    [Arguments(true, true, false, false)]
    [Arguments(false, true, true, false)]
    public async Task A_foreground_turn_needs_working_and_the_daemons_attestation(
            bool awaitingInput, bool turnAttested, bool pending, bool expected) {
        var status = SessionStatusDots.Present("Running", awaitingInput, waitsOnUser: false, liveSubagents: null, pending,
            usageLimitSummary: null, launchStage: null, elapsed: null, turnAttested: turnAttested);

        await Assert.That(status.InForegroundTurn).IsEqualTo(expected);
    }

    [Test]
    public async Task A_remote_row_carries_no_subagent_count() {
        var row = AgentRow.FromRemote(new AgentInstanceDto {
            AgentId = "r1", Status = "Running", DaemonName = "d", OwnerUserId = "u", Vendor = "claude", RepoOwner = "o", RepoName = "r",
        });

        await Assert.That(row.LiveSubagents).IsNull();
    }

    [Test]
    public async Task A_row_carries_the_account_its_lane_reports() {
        var remote = AgentRow.FromRemote(new AgentInstanceDto {
            AgentId = "r1", Status = "Running", DaemonName = "d", OwnerUserId = "u", Vendor = "claude",
            AccountDirectory = "/home/me/.claude-work", AccountId = "acc1", AccountLabel = "work",
        });
        var local = AgentRow.FromLocal(
            new("a1", "agent", "claude", "/repo", "Running", null, null, null, DateTime.UtcNow, null, null,
                AccountDirectory: "/home/me/.claude", AccountId: null, AccountLabel: ".claude"),
            new("path:/repo", "repo"));

        await Assert.That((remote.AccountDirectory, remote.AccountId, remote.AccountLabel)).IsEqualTo(("/home/me/.claude-work", "acc1", "work"));
        await Assert.That((local.AccountDirectory, local.AccountId, local.AccountLabel)).IsEqualTo(("/home/me/.claude", (string?)null, ".claude"));
    }

    static readonly RepoIdentity Repo = new("path:/repo", "repo");

    [Test]
    [Arguments("idle")]
    [Arguments("Idle")]
    public async Task Explicit_remote_idle_matches_the_local_idle_indicator(string status) {
        var row = AgentRow.FromRemote(new AgentInstanceDto {
            AgentId = "r1", Status = status, DaemonName = "rail-qa", Vendor = "claude",
        });
        var remote = SessionStatusDots.ForRow(row, pending: false);
        var local = SessionStatusDots.ForRow(Local("a1", awaiting: true), pending: false);
        await Assert.That(remote.Kind).IsEqualTo(local.Kind);
        await Assert.That(remote.ShowsClock).IsTrue();
        await Assert.That(remote.ShowsSettledMark).IsFalse();
        await Assert.That(remote.IsWarning).IsTrue();
        // Presentation parity does not fabricate the local daemon's input/attention facts.
        await Assert.That(row.AwaitingInput).IsNull();
        await Assert.That(AgentAttention.NeedsAttention(row)).IsFalse();
        await Assert.That(SessionStatusDots.ForRow(row, pending: true).Kind).IsEqualTo(AgentStatusKind.NeedsYou);
        await Assert.That(SessionStatusDots.ForRow(row, pending: false, answerExpected: true).Kind).IsEqualTo(AgentStatusKind.Answer);
    }

    /// A remote row reads the server's turn verdict as a local row reads the daemon's. Without one, its bare Running
    /// claims no turn.
    [Test]
    [Arguments(false, AgentStatusKind.Working, "Working")]
    [Arguments(true, AgentStatusKind.Idle, "Idle")]
    [Arguments(null, AgentStatusKind.Other, "Running")]
    public async Task A_remote_running_row_reads_the_servers_turn_verdict(bool? awaiting, AgentStatusKind kind, string label) {
        var row = AgentRow.FromRemote(new AgentInstanceDto {
            AgentId = "r1", Status = "running", DaemonName = "d", OwnerUserId = "u", Vendor = "claude", AwaitingInput = awaiting,
        });

        var status = SessionStatusDots.ForRow(row, pending: false);

        await Assert.That(status.Kind).IsEqualTo(kind);
        await Assert.That(status.Label).IsEqualTo(label);
        await Assert.That(status.IsInFlight).IsEqualTo(awaiting != true);
    }

    /// The server's idle flag replaces the live "Running" and its in-flight ring, the word the web and
    /// `kcap sessions` already use, and the tip says the session has not ended.
    [Test]
    public async Task A_stale_row_reads_stale_rather_than_running() {
        var status = SessionStatusDots.ForRow(Local("a") with { IsStale = true }, pending: false);

        await Assert.That(status.Kind).IsEqualTo(AgentStatusKind.Stale);
        await Assert.That(status.Label).IsEqualTo("Stale");
        await Assert.That(status.AccessibleName).IsEqualTo("No activity for over an hour");

        var tip = KcapTip.Session(status, "Inspect transcript", machine: null, checkout: null);
        await Assert.That(tip.StateDetail).IsEqualTo("No activity for over an hour");
        await Assert.That(tip.Description).Contains("Stale\nNo activity for over an hour");
        await Assert.That(tip.Details!.Any(detail => detail.Value == tip.StateDetail)).IsFalse();
        await Assert.That(tip.Details!.Select(detail => detail.Value)).Contains(SessionStatusDots.StaleNextStep);
        await Assert.That(status.IsInFlight).IsFalse();
        await Assert.That(status.IsWarning).IsTrue();
        await Assert.That(status.ShowsClock).IsTrue();
    }

    /// A parked reviewer waits on its flow rather than on the user, so it settles instead of asking for attention,
    /// and the server's idle flag, normal for a reviewer between rounds, never turns it Stale.
    [Test]
    public async Task A_parked_row_reads_parked_and_settled_rather_than_stale() {
        var status = SessionStatusDots.Present(AgentRow.ParkedStatus, awaitingInput: null, waitsOnUser: false,
            liveSubagents: null, pending: false, usageLimitSummary: null, launchStage: null, elapsed: null, stale: true);

        await Assert.That(status.Kind).IsEqualTo(AgentStatusKind.Parked);
        await Assert.That(status.Label).IsEqualTo("Parked");
        await Assert.That(status.AccessibleName).IsEqualTo("Parked between review rounds");
        await Assert.That(status.Tip).Contains(SessionStatusDots.ParkedNextStep);
        await Assert.That(status.IsWarning).IsFalse();
        await Assert.That(status.IsInFlight).IsFalse();
        await Assert.That(status.ShowsClock).IsFalse();
        await Assert.That(status.ShowsSettledMark).IsTrue();
    }

    /// Only the bare "Running" gives way: what the daemon reported about the agent still stands.
    [Test]
    [Arguments("Running", false, AgentStatusKind.Working)]
    [Arguments("Running", true, AgentStatusKind.Idle)]
    [Arguments("Idle", null, AgentStatusKind.Idle)]
    [Arguments("Failed", null, AgentStatusKind.Failed)]
    [Arguments("Completed", null, AgentStatusKind.Done)]
    public async Task The_stale_flag_never_outranks_a_reported_state(string status, bool? awaiting, AgentStatusKind expected) {
        var row = Local("a", status: status, awaiting: awaiting) with { IsStale = true };

        await Assert.That(SessionStatusDots.ForRow(row, pending: false).Kind).IsEqualTo(expected);
    }

    /// <summary>A dead daemon's registry row still says Running, stale or not; drawn as live it offers what nothing can answer.</summary>
    [Test]
    public async Task A_row_whose_daemon_is_down_reads_daemon_not_running_ahead_of_stale_and_a_pending_card() {
        var row = AgentRow.FromRemote(new AgentInstanceDto {
            AgentId = "r1", Status = "Running", DaemonName = "d", OwnerUserId = "u", Vendor = "claude", RepoOwner = "o", RepoName = "r",
        }) with { Status = AgentRow.DaemonDownStatus, IsStale = true };

        var status  = SessionStatusDots.ForRow(row, pending: false);
        var pending = SessionStatusDots.ForRow(row, pending: true);

        await Assert.That(status.Kind).IsEqualTo(AgentStatusKind.DaemonDown);
        await Assert.That(status.Label).IsEqualTo("Daemon not running");
        await Assert.That(status.AccessibleName).IsEqualTo("Its daemon is not running");
        await Assert.That(status.IsWarning).IsTrue();
        await Assert.That(status.IsInFlight).IsFalse();
        await Assert.That(pending.Kind).IsEqualTo(AgentStatusKind.DaemonDown);
        await Assert.That(SessionStatusDots.Rollup([row, Local("w", awaiting: false)], new HashSet<string>())!.AccessibleName)
            .IsEqualTo("1 session has no daemon running");
    }

    [Test]
    public async Task A_stale_row_asks_nothing_of_a_collapsed_group() {
        await Assert.That(SessionStatusDots.Rollup([Local("a") with { IsStale = true }], new HashSet<string>())).IsNull();
    }

    static AgentRow Local(string id, string status = "Running", bool? awaiting = null, int? subagents = null, string? title = null) =>
        AgentRow.FromLocal(
            new(id, "agent", "claude", "/repo", status, null, null, null, DateTime.UtcNow, null, null,
                Title: title, AwaitingInput: awaiting, LiveSubagents: subagents),
            Repo);

    /// A dialog on the terminal blocks the agent whatever the turn verdict says, so a row reads
    /// Needs you even mid-turn, and the worktree counts it.
    [Test]
    public async Task A_terminal_dialog_makes_a_working_row_need_you() {
        var dialog = new TerminalDialogDto("Trust this MCP server?", "", ["Yes", "No"], 0, "");
        var row = AgentRow.FromLocal(
            new("a", "agent", "claude", "/repo", "Running", null, null, null, DateTime.UtcNow, null, null,
                AwaitingInput: false, TerminalDialog: dialog),
            Repo);

        var status = SessionStatusDots.ForRow(row, pending: false);
        await Assert.That(status.Kind).IsEqualTo(AgentStatusKind.NeedsYou);
        await Assert.That(status.Tip).Contains("Waiting for you in Terminal");
        await Assert.That(status.Tip).DoesNotContain("Pending response");
        await Assert.That(AgentAttention.NeedsAttention(row)).IsTrue();
        await Assert.That(AgentAttention.NeedsAttention(row with { TerminalDialog = null })).IsFalse();
    }

    [Test]
    public async Task One_verdict_ranks_failed_then_needs_you_then_working_then_idle() {
        var failed = SessionStatusDots.ForRow(Local("a", status: "Failed", awaiting: true), pending: false);
        await Assert.That(failed.Kind).IsEqualTo(AgentStatusKind.Failed);
        await Assert.That(failed.Label).IsEqualTo("Failed");

        var pending = SessionStatusDots.ForRow(Local("a", awaiting: false, subagents: 2), pending: true);
        await Assert.That(pending.Kind).IsEqualTo(AgentStatusKind.NeedsYou);
        await Assert.That(pending.AccessibleName).IsEqualTo("Needs you");
        await Assert.That(pending.Tip).StartsWith("Needs you\n");
        await Assert.That(pending.Tip).Contains("Pending response");
        await Assert.That(pending.Tip).Contains("2 subagents running");
        await Assert.That(pending.Pulses).IsFalse();

        var working = SessionStatusDots.ForRow(Local("a", awaiting: false), pending: false);
        await Assert.That(working.Kind).IsEqualTo(AgentStatusKind.Working);
        await Assert.That(working.Pulses).IsTrue();

        var idle = SessionStatusDots.ForRow(Local("a", awaiting: true), pending: false);
        await Assert.That(idle.Kind).IsEqualTo(AgentStatusKind.Idle);
        await Assert.That(idle.AccessibleName).IsEqualTo("Idle");
        await Assert.That(idle.Tip).StartsWith("Idle\n");
        await Assert.That(idle.Pulses).IsFalse();

        var done = SessionStatusDots.ForRow(Local("a", status: "Completed"), pending: false);
        await Assert.That(done.Kind).IsEqualTo(AgentStatusKind.Done);
        await Assert.That(done.Label).IsEqualTo("Done");
        await Assert.That(done.ShowsSettledMark).IsTrue();
        await Assert.That(done.ShowsRing).IsFalse();
    }

    /// A removed remote row republishes its last word, Running, as ended: it must read settled.
    [Test]
    public async Task An_ended_running_session_shows_the_dash_not_the_ring() {
        var live = SessionStatusDots.Present("Running", null, false, null, false, null, null, null);
        var ended = SessionStatusDots.Present("Running", null, false, null, false, null, null, null, ended: true);

        await Assert.That(live.ShowsRing).IsTrue();
        await Assert.That(ended.Label).IsEqualTo("Running");
        await Assert.That(ended.ShowsRing).IsFalse();
        await Assert.That(ended.IsInFlight).IsFalse();
        await Assert.That(ended.ShowsSettledMark).IsTrue();
    }

    /// Background work under a waiting agent is no turn: it reads Idle, so a command that hangs
    /// never passes for a busy agent, and the tip still names what runs.
    [Test]
    public async Task A_waiting_agent_with_background_work_reads_idle_and_names_the_work() {
        var status = SessionStatusDots.ForRow(Local("a", awaiting: true, subagents: 1), pending: false, work: new(Commands: 2, Subagents: 0));

        await Assert.That(status.Kind).IsEqualTo(AgentStatusKind.Idle);
        await Assert.That(status.Pulses).IsFalse();
        await Assert.That(status.Tip).Contains("1 subagent running");
        await Assert.That(status.Tip).Contains("2 commands running");
    }

    [Test]
    public async Task A_collapsed_group_reads_a_waiting_session_with_background_work_as_idle() {
        var row = Local("a", awaiting: true, subagents: 0, title: "Paused");

        var rollup = SessionStatusDots.Rollup([row], new HashSet<string>(),
            work: new Dictionary<string, RunningWork> { [row.Key] = new(0, 1) });

        await Assert.That(rollup!.Label).IsEqualTo("Idle");
        await Assert.That(rollup.AccessibleName).IsEqualTo("1 session idle");
    }

    [Test]
    public async Task A_collapsed_group_names_how_many_share_the_dominant_status() {
        var idle = Local("a", awaiting: true, title: "First");
        var also = Local("b", awaiting: true, title: "Second");
        var rollup = SessionStatusDots.Rollup([idle, also], new HashSet<string>());
        await Assert.That(rollup).IsNotNull();
        await Assert.That(rollup!.Label).IsEqualTo("Idle");
        await Assert.That(rollup.AccessibleName).IsEqualTo("2 sessions idle");
        await Assert.That(rollup.Tip).Contains("First —");
        await Assert.That(rollup.Tip).Contains("Second —");

        var mixed = SessionStatusDots.Rollup(
            [Local("a", status: "Failed", title: "Broken"), Local("b", awaiting: true, title: "Waiting")],
            new HashSet<string>());
        await Assert.That(mixed!.Label).IsEqualTo("Failed");
        await Assert.That(mixed.AccessibleName).IsEqualTo("1 session failed");
        await Assert.That(mixed.Tip).Contains("Waiting —");

        await Assert.That(SessionStatusDots.Rollup([Local("a")], new HashSet<string>())).IsNull();
    }

    /// A busy group's hover names only the sessions that surfaced, one line each, and caps the list.
    [Test]
    public async Task A_rollup_tip_lists_only_surfaced_sessions_up_to_a_cap() {
        var rows = new[] {
            Local("a", status: "Completed", title: "Finished"),
            Local("b", title: "Busy"),
            Local("c", awaiting: true, title: "One"), Local("d", awaiting: true, title: "Two"),
            Local("e", awaiting: true, title: "Three"), Local("f", awaiting: true, title: "Four"),
            Local("g", awaiting: true, title: "Five"),
        };

        var rollup = SessionStatusDots.Rollup(rows, new HashSet<string>())!;

        await Assert.That(rollup.Tip).DoesNotContain("Finished");
        await Assert.That(rollup.Tip).DoesNotContain("Harness");
        await Assert.That(rollup.Tip.Split('\n').Length).IsEqualTo(6);
        await Assert.That(rollup.Tip).EndsWith("and 1 more");
    }

    [Test]
    public async Task A_tip_labels_the_requester_and_the_borrowed_checkout_but_not_the_session_id() {
        var row = AgentRow.FromLocal(
            new("a", "agent", "claude", "/repo", "Running", null, null, null, DateTime.UtcNow, null,
                "ada@example.com", AwaitingInput: false, SessionId: "abc123", BorrowedFrom: "/repo/wt"),
            Repo);
        var status = SessionStatusDots.ForRow(row, pending: false);

        await Assert.That(status.Tip.Split('\n')[0]).IsEqualTo("Working");
        await Assert.That(status.Tip).StartsWith("Working\n");

        var timed = SessionStatusDots.Present(
            "Running", false, false, null, false, null, null, "Working for 2m 39s");
        await Assert.That(timed.Label).IsEqualTo("Working");
        await Assert.That(timed.Tip).IsEqualTo("Working for 2m 39s");

        var asked = SessionStatusDots.Present(
            "Running", true, true, null, pending: true, null, null, null, answerExpected: true);
        await Assert.That(asked.Kind).IsEqualTo(AgentStatusKind.Answer);
        await Assert.That(asked.Label).IsEqualTo("Answer");
        await Assert.That(asked.Tip).IsEqualTo("An answer is expected");
        await Assert.That(asked.Tip).DoesNotContain("Idle");
        await Assert.That(status.Tip).DoesNotContain("abc123");

        var named = SessionStatusDots.ForRow(row with { Model = "claude-opus-5" }, pending: false);
        await Assert.That(named.Tip).Contains("Model\nClaude Opus 5");
        await Assert.That(named.Tip).Contains("Harness\nClaude Code");
        await Assert.That(status.Tip).Contains("\n\nRequester\nada@example.com");
        await Assert.That(status.Tip).Contains("\n\nBorrowed from\n/repo/wt");
    }

    [Test]
    public async Task A_resuming_row_is_in_flight_and_pulses() {
        var status = SessionStatusDots.ForRow(Local("a", status: "Resuming"), pending: false);

        await Assert.That(status.Kind).IsEqualTo(AgentStatusKind.Resuming);
        await Assert.That(status.Label).IsEqualTo("Resuming");
        await Assert.That(status.IsInFlight).IsTrue();
        await Assert.That(status.Pulses).IsTrue();
        await Assert.That(status.ShowsRing).IsTrue();
        await Assert.That(status.IsWarning).IsFalse();
        await Assert.That(status.Tip).Contains("Resuming after a daemon restart");
    }

    [Test]
    public async Task An_interrupted_row_needs_attention_and_names_the_reason() {
        var row = AgentRow.FromLocal(
            new("a", "agent", "claude", "/repo", "Interrupted", null, null, null, DateTime.UtcNow, null, null, Interruption: "too_old"),
            Repo);

        var status = SessionStatusDots.ForRow(row, pending: false);

        await Assert.That(row.Interruption).IsEqualTo("too_old");
        await Assert.That(status.Kind).IsEqualTo(AgentStatusKind.Interrupted);
        await Assert.That(status.Label).IsEqualTo("Interrupted");
        await Assert.That(status.IsWarning).IsTrue();
        await Assert.That(status.ShowsPause).IsTrue();
        await Assert.That(status.IsInFlight).IsFalse();
        await Assert.That(status.Pulses).IsFalse();
        await Assert.That(status.Facts.Select(f => (f.Text, f.Caption))).Contains(("It was idle too long to resume", "Reason"));
        await Assert.That(AgentAttention.NeedsAttention(row)).IsTrue();
    }

    [Test]
    public async Task An_interrupted_row_with_no_reason_still_says_how_to_retry() {
        var status = SessionStatusDots.ForRow(Local("a", status: "Interrupted"), pending: false);

        await Assert.That(status.Tip).Contains("kcap agent resume a");
        await Assert.That(status.Facts.Any(f => f.Caption == "Reason")).IsFalse();
    }

    [Test]
    public async Task A_rollup_puts_an_interrupted_session_ahead_of_working_and_resuming_ones() {
        var rows = new[] { Local("w", awaiting: false), Local("r", status: "Resuming"), Local("i", status: "Interrupted") };

        var rollup = SessionStatusDots.Rollup(rows, new HashSet<string>())!;
        var resuming = SessionStatusDots.Rollup([Local("r", status: "Resuming"), Local("s", status: "Resuming")], new HashSet<string>())!;

        await Assert.That(rollup.Kind).IsEqualTo(AgentStatusKind.Interrupted);
        await Assert.That(rollup.AccessibleName).IsEqualTo("1 session interrupted");
        await Assert.That(resuming.AccessibleName).IsEqualTo("2 sessions resuming");
    }

    /// The wake-up line sits right under the status word, ahead of the harness and the model.
    [Test]
    public async Task A_wake_up_fact_follows_the_status_sentence() {
        var status = SessionStatusDots.Present("Running", true, true, null, false, null, null, null,
            harness: "Claude Code", wakeUp: "Wake-up at 13:59 (in 4m)");

        await Assert.That(status.Label).IsEqualTo("Idle");
        await Assert.That(status.Facts[1].Text).IsEqualTo("Wake-up at 13:59 (in 4m)");
        await Assert.That(status.Facts[2].Caption).IsEqualTo("Harness");
    }

    /// The rollup keeps one line per session, so the wake-up rides on that session's line.
    [Test]
    public async Task A_rollup_carries_each_rows_wake_up_fact() {
        var row = Local("a", awaiting: true, title: "Waiting");
        var other = Local("b", awaiting: true, title: "Quiet");

        var rollup = SessionStatusDots.Rollup([row, other], new HashSet<string>(),
            wakeUps: new Dictionary<string, string> { [row.Key] = "Wake-up at 13:59 (in 4m)" });

        await Assert.That(rollup!.Tip.Split('\n')).IsEquivalentTo(
            ["2 sessions idle", "Waiting — Idle · Wake-up at 13:59 (in 4m)", "Quiet — Idle"]);
    }
}
