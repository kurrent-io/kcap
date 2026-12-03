using System.Diagnostics;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Resume;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>
/// A keep-agents shutdown stops interactive agents so a successor daemon can resume them: it reports
/// no ending for them and leaves their ledger entry, ring, worktree and PID record behind. An
/// end-agents shutdown ends every agent as it always has.
/// </summary>
public class AgentOrchestratorStopForResumeTests {
    const string InstanceId = "instance-predecessor";

    /// The harness deletes its own daemon store on dispose, so what the shutdown leaves behind is
    /// read from a store this test owns.
    [TempDaemonPaths] public required TempDaemonStore Store { get; init; }

    [Test]
    public async Task KeepAgents_marks_interactive_agents_resuming_and_reports_no_shutdown_failure() {
        var server = new CaptureServerConnection();
        var orch   = Build(server);
        Seed(orch, "keep-1");
        Seed(orch, "keep-2");

        await orch.DisposeAsync();

        await Assert.That(server.ShutdownReports).IsEmpty();

        foreach (var id in new[] { "keep-1", "keep-2" }) {
            var entry = Ledger().TryRead(id);
            await Assert.That(entry).IsNotNull();
            await Assert.That(entry!.State).IsEqualTo(ResumeState.Resuming);
            await Assert.That(entry.PredecessorInstanceId).IsEqualTo(InstanceId);
            await Assert.That(entry.ResumingAt).IsNotNull();
        }
    }

    /// <summary>The turn in flight at a keep stop may never reach the server as interrupted: the stop records it on the
    /// entry for the successor. An idle agent carries forward a cut an earlier stop recorded until the server accepted its
    /// marker, and never one it accepted, which would mark the turn twice. The fake's graceful stop clears its turn, as a
    /// real interrupt does, so the turn is read before the stop interrupts it.</summary>
    [Test]
    [Arguments(null, "turn-7", false, "turn-7")]
    [Arguments(null, null, false, null)]
    [Arguments("turn-7", null, false, "turn-7")]
    [Arguments("turn-7", null, true, null)]
    [Arguments("turn-7", "turn-9", false, "turn-9")]
    public async Task KeepAgents_records_the_turn_it_cut(string? owed, string? inFlight, bool recorded, string? expected) {
        var orch  = Build(new CaptureServerConnection());
        var agent = Seed(orch, "cut-1", runtime: new FakeHostedAgentRuntime("codex", emitsTerminalOutput: false) { InFlightTurnId = inFlight });
        agent.CutTurnRecorded = recorded;
        Ledger().TryUpdateUnderLock("cut-1", e => e with { CutTurnId = owed }, TimeSpan.FromSeconds(5));

        await orch.DisposeAsync();

        await Assert.That(Ledger().TryRead("cut-1")!.CutTurnId).IsEqualTo(expected);
    }

    /// <summary>Rewriting a resumed agent's entry keeps the cut turn it was handed until the server accepted the marker,
    /// and never writes back one it accepted.</summary>
    [Test]
    [Arguments(false, "turn-7")]
    [Arguments(true, null)]
    public async Task A_resumed_entry_keeps_the_cut_turn_only_until_its_marker_is_recorded(bool recorded, string? expected) {
        var orch  = Build(new CaptureServerConnection());
        await using var _ = orch;
        var agent = Seed(orch, "cut-2", runtime: new FakeHostedAgentRuntime("codex", emitsTerminalOutput: false));
        agent.CutTurnRecorded = recorded;

        orch.WriteResumedLedger(agent, Ledger().TryRead("cut-2")! with { CutTurnId = "turn-7" });

        await Assert.That(Ledger().TryRead("cut-2")!.CutTurnId).IsEqualTo(expected);
    }

    /// <summary>Another process can remove a live agent's entry: the daemon still knows everything it holds, so a keep
    /// records it again rather than ending the agent.</summary>
    [Test]
    public async Task KeepAgents_records_again_a_live_agents_entry_that_went_missing() {
        var server = new CaptureServerConnection();
        var orch   = Build(server);
        var agent  = Seed(orch, "lost-entry", contextTools: ["read_log", "post_reply"]);
        agent.SessionId = "session-lost";
        File.Move(Ledger().EntryPath("lost-entry"), Ledger().EntryPath("lost-entry") + ".corrupt");

        await orch.DisposeAsync();

        var entry = Ledger().TryRead("lost-entry");
        await Assert.That(entry).IsNotNull();
        await Assert.That(entry!.State).IsEqualTo(ResumeState.Resuming);
        await Assert.That(entry.SessionId).IsEqualTo("session-lost");
        await Assert.That(entry.Launch.ContextTools!).IsEquivalentTo(["read_log", "post_reply"]);
        await Assert.That(server.ShutdownReports).IsEmpty();
    }

    /// <summary>The command that asked for the stop names each agent it could not keep, and why; a kept one is not named.</summary>
    [Test]
    public async Task KeepAgents_reports_each_agent_it_ends_and_why() {
        var orch = Build(new CaptureServerConnection());
        Seed(orch, "kept");
        AgentOrchestratorHarness.SeedAcpAgent(orch, "review-1", new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: true), kind: LaunchKind.Review);
        var ended = Seed(orch, "ended");
        Ledger().TryUpdateUnderLock("ended", e => e with {
            EndCommittedAt = DateTimeOffset.UnixEpoch, EndCommittedEpoch = e.RunEpoch, EndCommittedSession = ended.SessionId,
        }, TimeSpan.FromSeconds(1));

        await orch.DisposeAsync();

        var report = KeepStopReport.Take(Store.Store, "test");
        await Assert.That(report!.Select(a => (a.AgentId, a.Reason)).ToArray()).IsEquivalentTo(
            [("ended", KeepStopReport.SessionEnded), ("review-1", KeepStopReport.NotResumable)]);
    }

    /// <summary>Whether the agent was waiting at shutdown is what decides if its successor nudges it.</summary>
    [Test]
    public async Task KeepAgents_records_whether_each_agent_was_waiting_for_input() {
        var orch = Build(new CaptureServerConnection());
        Seed(orch, "idle").ActivityClock.SetAwaitingInput(true);
        Seed(orch, "working").ActivityClock.SetAwaitingInput(false);

        await orch.DisposeAsync();

        await Assert.That(Ledger().TryRead("idle")!.AwaitingInput).IsTrue();
        await Assert.That(Ledger().TryRead("working")!.AwaitingInput).IsFalse();
    }

    /// <summary>The stop kills a background subagent, and only the nudge gets the parent to pick its work up:
    /// the turn having ended says nothing about it.</summary>
    [Test]
    public async Task KeepAgents_records_a_waiting_agent_with_a_live_subagent_as_not_waiting() {
        var orch    = Build(new CaptureServerConnection());
        var running = Seed(orch, "subagent-running").ActivityClock;
        running.SetAwaitingInput(true);
        running.SubagentSeen("child", 1);
        var finished = Seed(orch, "subagent-finished").ActivityClock;
        finished.SetAwaitingInput(true);
        finished.SubagentSeen("child", 1);
        finished.SubagentStopped("child", 2);

        await orch.DisposeAsync();

        await Assert.That(Ledger().TryRead("subagent-running")!.AwaitingInput).IsFalse();
        await Assert.That(Ledger().TryRead("subagent-finished")!.AwaitingInput).IsTrue();
    }

    [Test]
    public async Task KeepAgents_persists_the_ring_and_keeps_the_worktree_pid_record_and_vendor_state() {
        using var tmp      = new TempDir();
        var       worktree = tmp.CreateDir("worktree");
        var       vendor   = new SpyHostedAgentRuntimeFactory("cursor");
        var       orch     = Build(new CaptureServerConnection(), vendor);
        var       agent    = Seed(orch, "keep-ring", worktree);
        agent.OutputBuffer.Append("first "u8.ToArray());
        agent.OutputBuffer.Append("second"u8.ToArray());
        var snapshot = agent.OutputBuffer.Snapshot();
        orch.WritePidRecordForTest(new AgentPidRecord(
            "keep-ring", 999_999, "identity", PidIdentityKind.Present, "Default", "cursor", null, null,
            orch.DaemonIdForTest, orch.DaemonEpochForTest, TimeProvider.System.GetUtcNow()));

        await orch.DisposeAsync();

        var ringPath = Ledger().RingPath("keep-ring");
        await Assert.That(File.ReadAllBytes(ringPath)).IsEquivalentTo(snapshot);
        await Assert.That(Directory.Exists(worktree)).IsTrue();
        await Assert.That(new AgentPidRecordStore(Store.Store.StateDirectory("test"), NullLogger.Instance).Exists("keep-ring")).IsTrue();
        await Assert.That(vendor.Released).IsEmpty();

        if (!OperatingSystem.IsWindows())
            await Assert.That(File.GetUnixFileMode(ringPath)).IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Test]
    public async Task KeepAgents_calls_graceful_stop_before_terminate() {
        var orch    = Build(new CaptureServerConnection());
        var runtime = new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: true);
        Seed(orch, "keep-order", runtime: runtime);

        await orch.DisposeAsync();

        await Assert.That(string.Join(",", runtime.StopCalls)).IsEqualTo("graceful,terminate");
    }

    /// The stop must fit a supervisor's exit budget: a child that ignores the graceful request is
    /// terminated once the grace runs out, however long the request itself would block.
    [Test]
    public async Task KeepAgents_terminates_a_runtime_that_never_exits_once_the_grace_runs_out() {
        var orch    = Build(new CaptureServerConnection());
        var runtime = new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: true) { NeverExitsOnItsOwn = true };
        Seed(orch, "keep-stuck", runtime: runtime);
        await Assert.That(orch.ShutdownStopGrace).IsEqualTo(TimeSpan.FromSeconds(5));
        orch.ShutdownStopGrace = TimeSpan.FromMilliseconds(200);

        var elapsed = Stopwatch.StartNew();
        await orch.DisposeAsync();
        elapsed.Stop();

        await Assert.That(string.Join(",", runtime.StopCalls)).IsEqualTo("graceful,terminate");
        await Assert.That(elapsed.Elapsed).IsLessThan(orch.ShutdownStopGrace + TimeSpan.FromSeconds(3));
        await Assert.That(Ledger().TryRead("keep-stuck")!.State).IsEqualTo(ResumeState.Resuming);
    }

    /// <summary>An end-agents shutdown really ends its agents, so their vendor resume state goes too.</summary>
    [Test]
    public async Task EndAgents_keeps_todays_shutdown_report_and_releases_vendor_state() {
        var server = new CaptureServerConnection();
        var vendor = new SpyHostedAgentRuntimeFactory("cursor");
        var orch   = Build(server, vendor);
        orch.ShutdownIntent = ShutdownIntent.EndAgents;
        Seed(orch, "end-1");
        Seed(orch, "end-2");

        await orch.DisposeAsync();

        foreach (var id in new[] { "end-1", "end-2" }) {
            await Assert.That(server.ShutdownReports.Count(r => r.AgentId == id)).IsEqualTo(1);
            await Assert.That(server.ShutdownReports)
                .Contains((id, "Failed", AgentOrchestrator.DaemonShutdownStopReason, false));
            await Assert.That(Ledger().TryRead(id)).IsNull();
        }

        await Assert.That(vendor.Released).IsEquivalentTo(["end-1", "end-2"]);
    }

    /// <summary>An end-agents shutdown also ends a resume no agent is running yet: its entry goes with its attachments
    /// and vendor resume state. An interrupted entry is the operator's to resume, so it keeps everything.</summary>
    [Test]
    public async Task EndAgents_releases_what_a_pending_resume_kept_but_not_an_interrupted_one() {
        var vendor = new SpyHostedAgentRuntimeFactory("cursor");
        var orch   = Build(new CaptureServerConnection(), vendor);
        orch.ShutdownIntent = ShutdownIntent.EndAgents;
        LedgerOnly("pending-1", ResumeState.Resuming);
        LedgerOnly("interrupted-1", ResumeState.Interrupted);
        var pending     = Directory.CreateDirectory(orch.AttachmentStore.DirectoryFor("pending-1")).FullName;
        var interrupted = Directory.CreateDirectory(orch.AttachmentStore.DirectoryFor("interrupted-1")).FullName;

        await orch.DisposeAsync();

        await Assert.That(Ledger().TryRead("pending-1")).IsNull();
        await Assert.That(vendor.Released).IsEquivalentTo(["pending-1"]);
        await Assert.That(Directory.Exists(pending)).IsFalse();
        await Assert.That(Ledger().TryRead("interrupted-1")).IsNotNull();
        await Assert.That(Directory.Exists(interrupted)).IsTrue();
    }

    void LedgerOnly(string agentId, ResumeState state) {
        var stamp  = TimeProvider.System.GetUtcNow();
        var launch = new ResumeLaunchDescriptor(
            Prompt: "build the thing", Model: "auto", Effort: null, RepoPath: "/repo",
            WorktreePath: $"/nonexistent/{agentId}", Work: WorkLocation.OwnedWorktree,
            GitRelativeCwd: null, SandboxPolicy: null, ApprovalPolicy: null, PermissionPreset: null,
            McpConfigPath: null, Title: "the thing", IsPrivate: false, Origin: "server",
            RequesterUserId: "user-1", RequesterDisplay: "User One", ConsentSource: "default",
            ConsentAt: stamp.ToString("O"), FlowRunId: null, FlowRole: null,
            WorktreeBranch: null, WorktreeIsStandalone: false, WorktreeSourceRepo: null);
        Ledger().Write(new ResumeLedgerEntry(
            ResumeLedgerEntry.CurrentSchemaVersion, agentId, "daemon-1", stamp, stamp, "cursor", "acp",
            $"session-{agentId}", "vendor-session-1", launch, state, Attempts: 0, LastError: null,
            PredecessorInstanceId: "instance-old", ResumingAt: state == ResumeState.Resuming ? stamp : null, DaemonInstanceId: null));
    }

    [Test]
    public async Task A_resumable_reviewer_is_parked_not_prepared() {
        var server = new CaptureServerConnection { ParkOutcome = ParkAck.Parked };
        var orch   = Build(server);
        var agent  = SeedResumableReviewer(orch, "park-on-shutdown", "thread-shutdown");

        await orch.DisposeAsync();

        await Assert.That(server.ParkReports)
            .Contains(("park-on-shutdown", "thread-shutdown", AgentOrchestrator.ReviewerParkedResumableReason));
        await Assert.That(agent.ResumePending).IsFalse();
        await Assert.That(Ledger().TryRead("park-on-shutdown")).IsNull();
        await Assert.That(server.ShutdownReports.Any(r => r.AgentId == "park-on-shutdown")).IsFalse();
    }

    /// Only a review-flow agent parks: an interactive Codex agent on the app-server transport stops for
    /// resume like any other interactive agent.
    [Test]
    public async Task An_interactive_app_server_agent_is_prepared_for_resume_not_parked() {
        var server = new CaptureServerConnection { ParkOutcome = ParkAck.Parked };
        var orch   = Build(server);
        var agent  = Seed(orch, "interactive-app-server", runtime: new AgentOrchestratorReviewerParkTests.FakeAppServerRuntime("thread-interactive"));

        await orch.DisposeAsync();

        await Assert.That(server.ParkReports.Any(r => r.AgentId == "interactive-app-server")).IsFalse();
        await Assert.That(agent.ResumePending).IsTrue();
        await Assert.That(Ledger().TryRead("interactive-app-server")!.State).IsEqualTo(ResumeState.Resuming);
    }

    /// A park waiting on the interactive stops would report its ack only after their grace, late in
    /// the exit budget; it goes out while a stuck interactive agent is still in its grace.
    [Test]
    public async Task A_park_is_reported_while_interactive_agents_are_still_stopping() {
        var parkEntered = new TaskCompletionSource();
        var server      = new CaptureServerConnection { ParkOutcome = ParkAck.Parked, ParkEntered = parkEntered };
        var orch        = Build(server);
        var stuck       = new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: true) { NeverExitsOnItsOwn = true };
        Seed(orch, "keep-slow", runtime: stuck);
        SeedResumableReviewer(orch, "park-early");
        string? interactiveAtPark = null;
        // The stuck agent exits once the park is reported, so its grace ends there rather than running out.
        _ = parkEntered.Task.ContinueWith(
            _ => {
                lock (stuck.StopCalls) interactiveAtPark = string.Join(",", stuck.StopCalls);
                stuck.ExitGate.TrySetResult();
            },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        await orch.DisposeAsync();

        await Assert.That(server.ParkReports.Any(r => r.AgentId == "park-early")).IsTrue();
        await Assert.That(interactiveAtPark).IsNotNull();
        await Assert.That(interactiveAtPark!).DoesNotContain("terminate");
    }

    [Test]
    public async Task Ring_replay_caps_at_MaxBytes_and_tolerates_truncation() {
        await using var orch = Build(new CaptureServerConnection());

        var oversized = orch.SeedAgentForTest("replay-big");
        var ring      = new byte[TerminalOutputBuffer.MaxBytes + 1];
        ring[0] = (byte) 'X';
        Array.Fill(ring, (byte) 'a', 1, ring.Length - 1);
        AgentOrchestrator.ReplayRing(oversized, ring);

        var replayed = oversized.OutputBuffer.Snapshot();
        var marker   = AgentOrchestrator.RestartMarker;
        await Assert.That(replayed.Length).IsLessThanOrEqualTo(TerminalOutputBuffer.MaxBytes);
        await Assert.That(replayed.AsSpan(replayed.Length - marker.Length).SequenceEqual(marker)).IsTrue();
        await Assert.That(Array.IndexOf(replayed, (byte) 'X')).IsEqualTo(-1);
        await Assert.That(replayed.Length - marker.Length).IsGreaterThan(0);

        var empty = orch.SeedAgentForTest("replay-empty");
        AgentOrchestrator.ReplayRing(empty, []);

        await Assert.That(empty.OutputBuffer.Snapshot()).IsEquivalentTo(marker);
    }

    /// <summary>A run whose session end was already committed may have that end on its way to the
    /// server, which would stop whatever a successor resumed under the id.</summary>
    [Test]
    public async Task A_committed_end_keeps_the_agent_from_being_marked_resuming() {
        var orch  = Build(new CaptureServerConnection());
        var agent = Seed(orch, "ended-1");
        var entry = Ledger().TryRead("ended-1")!;
        Ledger().Write(entry with { EndCommittedAt = TimeProvider.System.GetUtcNow(), EndCommittedSession = entry.SessionId });

        await orch.PrepareForResumeAsync(agent, CancellationToken.None);

        var kept = Ledger().TryRead("ended-1")!;
        await Assert.That(kept.State).IsEqualTo(ResumeState.Interrupted);
        await Assert.That(kept.LastError).IsEqualTo(AgentOrchestrator.EndCommittedInterruption);
        await Assert.That(agent.ResumePending).IsFalse();
        await Assert.That(agent.KeptInterrupted).IsTrue();
        await orch.DisposeAsync();
    }

    /// <summary>An operator's resume of a kept interruption needs what an automatic one does: the terminal ring, a
    /// graceful exit for the vendor to save its session, and whether the agent was waiting when it stopped. A resume
    /// still pending readiness when the end was committed is no longer one.</summary>
    [Test]
    public async Task A_kept_interruption_keeps_the_ring_and_waiting_state_and_drops_a_pending_resume() {
        var runtime = new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: true);
        var orch    = Build(new CaptureServerConnection());
        var agent   = Seed(orch, "ended-3", runtime: runtime);
        agent.OutputBuffer.Append("scrollback"u8.ToArray());
        var snapshot = agent.OutputBuffer.Snapshot();
        agent.ResumePending = true;
        var entry = Ledger().TryRead("ended-3")!;
        Ledger().Write(entry with { EndCommittedAt = TimeProvider.System.GetUtcNow(), EndCommittedSession = entry.SessionId, AwaitingInput = false });
        agent.ActivityClock.SetAwaitingInput(true);

        await orch.PrepareForResumeAsync(agent, CancellationToken.None);

        var kept = Ledger().TryRead("ended-3")!;
        await Assert.That(kept.State).IsEqualTo(ResumeState.Interrupted);
        await Assert.That(kept.AwaitingInput).IsTrue();
        await Assert.That(File.ReadAllBytes(Ledger().RingPath("ended-3"))).IsEquivalentTo(snapshot);
        await Assert.That(runtime.StopCalls).Contains("graceful");
        await Assert.That(agent.ResumePending).IsFalse();
        await Assert.That(agent.KeptInterrupted).IsTrue();
        await orch.DisposeAsync();
    }

    /// <summary>A live agent the restart cannot resume on its own still keeps what an operator's resume needs: its
    /// worktree, entry and PID record stay, and the shutdown reports it ended.</summary>
    [Test]
    public async Task KeepAgents_keeps_the_worktree_and_entry_of_an_agent_with_a_committed_end() {
        using var tmp      = new TempDir();
        var       worktree = tmp.CreateDir("worktree");
        var       server   = new CaptureServerConnection();
        var       orch     = Build(server);
        // Standalone, so an ordinary teardown would delete the directory.
        var agent = new AgentInstance(
            "ended-2", "goal", "default", null, worktree, "cursor",
            new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: true),
            new WorktreeInfo(worktree, "", worktree, IsStandalone: true), new CancellationTokenSource()) {
            CreatedAt     = TimeProvider.System.GetUtcNow().UtcDateTime,
            LastOutputAt  = TimeProvider.System.GetUtcNow().UtcDateTime,
            Status        = "Running",
            ActivityClock = new AgentActivityClock(TimeProvider.System),
        };
        orch.RegisterAgentForTest(agent);
        orch.WriteLedger(agent, cmd: null, origin: "server", consent: null);
        var entry = Ledger().TryRead("ended-2")!;
        Ledger().Write(entry with { EndCommittedAt = TimeProvider.System.GetUtcNow(), EndCommittedSession = entry.SessionId });
        orch.WritePidRecordForTest(new AgentPidRecord(
            "ended-2", 999_999, "identity", PidIdentityKind.Present, "Default", "cursor", null, null,
            orch.DaemonIdForTest, orch.DaemonEpochForTest, TimeProvider.System.GetUtcNow()));

        await orch.DisposeAsync();

        await Assert.That(Directory.Exists(worktree)).IsTrue();
        await Assert.That(Ledger().TryRead("ended-2")!.State).IsEqualTo(ResumeState.Interrupted);
        await Assert.That(new AgentPidRecordStore(Store.Store.StateDirectory("test"), NullLogger.Instance).Exists("ended-2")).IsTrue();
        await Assert.That(server.ShutdownReports).IsNotEmpty();
    }

    /// <summary>A turn after a soft end means the session ran on, even when the write that would clear the end is still
    /// queued when the shutdown takes the entry: the shutdown marks it resuming and drops the end.</summary>
    [Test]
    public async Task A_soft_end_the_session_outlived_does_not_block_the_resume() {
        var orch  = Build(new CaptureServerConnection());
        var agent = Seed(orch, "outlived-1");
        var entry = Ledger().TryRead("outlived-1")!;
        Ledger().Write(entry with {
            EndCommittedAt = TimeProvider.System.GetUtcNow().AddMinutes(-1), EndCommittedSession = entry.SessionId, EndCommittedSoft = true
        });
        Interlocked.Add(ref agent.UnpersistedWaitEdges, 1_000);
        agent.ActivityClock.SetAwaitingInput(false);

        await orch.PrepareForResumeAsync(agent, CancellationToken.None);

        var resuming = Ledger().TryRead("outlived-1")!;
        await Assert.That(resuming.State).IsEqualTo(ResumeState.Resuming);
        await Assert.That(resuming.EndCommittedAt).IsNull();
        await Assert.That(resuming.EndCommittedSoft).IsNull();
        await orch.DisposeAsync();
    }

    /// <summary>A stamp that names no session stands for ends the fence could not tell apart: it fences whichever session
    /// discovery settled on.</summary>
    [Test]
    public async Task An_end_naming_no_session_keeps_the_agent_from_being_marked_resuming() {
        var orch  = Build(new CaptureServerConnection());
        var agent = Seed(orch, "ambiguous-1");
        agent.SessionId = "session-b";
        orch.UpdateLedgerSession(agent);
        var entry = Ledger().TryRead("ambiguous-1")!;
        Ledger().Write(entry with { EndCommittedAt = TimeProvider.System.GetUtcNow(), EndCommittedSession = null });

        await orch.PrepareForResumeAsync(agent, CancellationToken.None);

        await Assert.That(Ledger().TryRead("ambiguous-1")!.State).IsEqualTo(ResumeState.Interrupted);
        await orch.DisposeAsync();
    }

    /// <summary>An end committed for an earlier session of the same process, as a Claude /clear does,
    /// leaves the current session resumable.</summary>
    [Test]
    public async Task An_end_committed_for_an_earlier_session_does_not_block_the_resume() {
        var orch  = Build(new CaptureServerConnection());
        var agent = Seed(orch, "cleared-1");
        agent.SessionId = "session-now";
        orch.UpdateLedgerSession(agent);
        var entry = Ledger().TryRead("cleared-1")!;
        Ledger().Write(entry with { EndCommittedAt = TimeProvider.System.GetUtcNow(), EndCommittedSession = "session-before" });

        await orch.PrepareForResumeAsync(agent, CancellationToken.None);

        await Assert.That(Ledger().TryRead("cleared-1")!.State).IsEqualTo(ResumeState.Resuming);
        await orch.DisposeAsync();
    }

    /// The successor shows and registers the entry's title until it reads the server's, so the entry
    /// carries the title the session has by the stop, never the launch-time cut of the goal.
    [Test]
    public async Task A_stop_for_resume_records_the_title_the_session_shows() {
        var orch     = Build(new CaptureServerConnection());
        var titled   = Seed(orch, "titled-1");
        var untitled = Seed(orch, "untitled-1");
        var launched = Ledger().TryRead("untitled-1")!.Launch.Title;
        orch.SetResolvedTitle(titled, "PONG reply test");

        await orch.PrepareForResumeAsync(titled, CancellationToken.None);
        await orch.PrepareForResumeAsync(untitled, CancellationToken.None);

        await Assert.That(Ledger().TryRead("titled-1")!.Launch.Title).IsEqualTo("PONG reply test");
        await Assert.That(Ledger().TryRead("untitled-1")!.Launch.Title).IsEqualTo(launched);
        await orch.DisposeAsync();
    }

    [Test]
    public async Task A_launch_records_the_daemon_epoch_it_runs_under() {
        var orch = Build(new CaptureServerConnection());
        Seed(orch, "epoch-1");

        var entry = Ledger().TryRead("epoch-1")!;

        await Assert.That(entry.RunEpoch).IsEqualTo(orch.DaemonEpochForTest);
        await Assert.That(entry.LaunchEpoch).IsEqualTo(orch.DaemonEpochForTest);
        await orch.DisposeAsync();
    }

    AgentOrchestrator Build(CaptureServerConnection server, IHostedAgentRuntimeFactory? vendor = null) => AgentOrchestratorHarness.BuildOrchestrator(
        server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
        extraRuntimeFactories: vendor is null ? null : [vendor],
        configure: c => {
            c.Store      = Store.Store;
            c.InstanceId = InstanceId;
        });

    ResumeLedgerStore Ledger() => ResumeLedgerStore.For(Store.Store, "test");

    static AgentInstance SeedResumableReviewer(AgentOrchestrator orch, string id, string threadId = "thread-1") {
        var agent = new AgentInstance(
            id, "review this", "default", null, "/repo", "codex",
            new AgentOrchestratorReviewerParkTests.FakeAppServerRuntime(threadId),
            new WorktreeInfo("/repo", "b", "/repo"),
            new CancellationTokenSource()) {
            CreatedAt     = TimeProvider.System.GetUtcNow().UtcDateTime,
            LastOutputAt  = TimeProvider.System.GetUtcNow().UtcDateTime,
            Kind          = LaunchKind.ReviewFlow,
            Status        = "Running",
            ActivityClock = new AgentActivityClock(TimeProvider.System),
            Work          = WorkLocation.BorrowedCwd
        };
        orch.RegisterAgentForTest(agent);

        return agent;
    }

    static AgentInstance Seed(
            AgentOrchestrator orch, string id, string? worktree = null, IHostedAgentRuntime? runtime = null, string[]? contextTools = null) {
        var agent = AgentOrchestratorHarness.SeedAcpAgent(
            orch, id, runtime ?? new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: true), worktreePath: worktree,
            contextServer: contextTools is null ? null : new Capacitor.Cli.Daemon.Services.ContextLog.ContextServerLaunch("server-1", "bridge", contextTools, "config"));
        orch.WriteLedger(agent, cmd: null, origin: "server", consent: null);

        return agent;
    }
}
