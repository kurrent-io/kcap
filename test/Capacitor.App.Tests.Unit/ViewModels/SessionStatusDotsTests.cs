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
        await Assert.That(remote.HasGlyph).IsFalse();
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

    /// A parked reviewer waits on its flow rather than on the user, so it draws no glyph asking for attention.
    [Test]
    public async Task A_parked_row_reads_parked_without_a_glyph() {
        var status = SessionStatusDots.Present(AgentRow.ParkedStatus, awaitingInput: null, waitsOnUser: false,
            liveSubagents: null, pending: false, usageLimitSummary: null, launchStage: null, elapsed: null);

        await Assert.That(status.Kind).IsEqualTo(AgentStatusKind.Parked);
        await Assert.That(status.Label).IsEqualTo("Parked");
        await Assert.That(status.AccessibleName).IsEqualTo("Parked between review rounds");
        await Assert.That(status.Tip).Contains(SessionStatusDots.ParkedNextStep);
        await Assert.That(status.IsInFlight).IsFalse();
        await Assert.That(status.HasGlyph).IsFalse();
    }

    /// <summary>A dead daemon's registry row still says Running; drawn as live it offers what nothing can answer.</summary>
    [Test]
    public async Task A_row_whose_daemon_is_down_reads_daemon_not_running_ahead_of_a_pending_card() {
        var row = AgentRow.FromRemote(new AgentInstanceDto {
            AgentId = "r1", Status = "Running", DaemonName = "d", OwnerUserId = "u", Vendor = "claude", RepoOwner = "o", RepoName = "r",
        }) with { Status = AgentRow.DaemonDownStatus };

        var status  = SessionStatusDots.ForRow(row, pending: false);
        var pending = SessionStatusDots.ForRow(row, pending: true);

        await Assert.That(status.Kind).IsEqualTo(AgentStatusKind.DaemonDown);
        await Assert.That(status.Label).IsEqualTo("Daemon not running");
        await Assert.That(status.AccessibleName).IsEqualTo("Its daemon is not running");
        await Assert.That(status.ShowsPause).IsTrue();
        await Assert.That(pending.Kind).IsEqualTo(AgentStatusKind.DaemonDown);
    }

    static AgentRow Local(string id, string status = "Running", bool? awaiting = null, int? subagents = null) =>
        AgentRow.FromLocal(
            new(id, "agent", "claude", "/repo", status, null, null, null, DateTime.UtcNow, null, null,
                AwaitingInput: awaiting, LiveSubagents: subagents),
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

        var working = SessionStatusDots.ForRow(Local("a", awaiting: false), pending: false);
        await Assert.That(working.Kind).IsEqualTo(AgentStatusKind.Working);

        var idle = SessionStatusDots.ForRow(Local("a", awaiting: true), pending: false);
        await Assert.That(idle.Kind).IsEqualTo(AgentStatusKind.Idle);
        await Assert.That(idle.AccessibleName).IsEqualTo("Idle");
        await Assert.That(idle.Tip).StartsWith("Idle\n");

        var done = SessionStatusDots.ForRow(Local("a", status: "Completed"), pending: false);
        await Assert.That(done.Kind).IsEqualTo(AgentStatusKind.Done);
        await Assert.That(done.Label).IsEqualTo("Done");
        await Assert.That(done.HasGlyph).IsFalse();
    }

    /// A removed remote row republishes its last word, Running, as ended: it must read settled.
    [Test]
    public async Task An_ended_running_session_is_not_running() {
        var live = SessionStatusDots.Present("Running", null, false, null, false, null, null, null);
        var ended = SessionStatusDots.Present("Running", null, false, null, false, null, null, null, ended: true);

        await Assert.That(live.IsRunningUnknownTurn).IsTrue();
        await Assert.That(ended.Label).IsEqualTo("Running");
        await Assert.That(ended.IsRunningUnknownTurn).IsFalse();
        await Assert.That(ended.HasGlyph).IsFalse();
    }

    /// Background work under a waiting agent is no turn: it reads Idle, so a command that hangs
    /// never passes for a busy agent, and the tip still names what runs.
    [Test]
    public async Task A_waiting_agent_with_background_work_reads_idle_and_names_the_work() {
        var status = SessionStatusDots.ForRow(Local("a", awaiting: true, subagents: 1), pending: false, work: new(Commands: 2, Subagents: 0));

        await Assert.That(status.Kind).IsEqualTo(AgentStatusKind.Idle);
        await Assert.That(status.Tip).Contains("1 subagent running");
        await Assert.That(status.Tip).Contains("2 commands running");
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
        await Assert.That(status.ShowsWorkingDots).IsTrue();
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
        await Assert.That(status.ShowsPause).IsTrue();
        await Assert.That(status.Facts.Select(f => (f.Text, f.Caption))).Contains(("It was idle too long to resume", "Reason"));
        await Assert.That(AgentAttention.NeedsAttention(row)).IsTrue();
    }

    [Test]
    public async Task An_interrupted_row_with_no_reason_still_says_how_to_retry() {
        var status = SessionStatusDots.ForRow(Local("a", status: "Interrupted"), pending: false);

        await Assert.That(status.Tip).Contains("kcap agent resume a");
        await Assert.That(status.Facts.Any(f => f.Caption == "Reason")).IsFalse();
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
}
