using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Recording;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Capacitor.Cli.Recording;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>
/// Covers the orchestrator wiring that ties ACP transcript forwarding into the launch/
/// teardown lifecycle — <c>AgentOrchestrator.HandleLaunchAgent</c>'s post-registration ACP
/// bind + forwarder start, and <see cref="AgentOrchestrator"/>'s teardown path's bounded final-drain
/// before <c>EndAgentSession</c>. Reuses the shared <see cref="AgentOrchestratorHarness"/> test
/// seam (<c>BuildOrchestrator</c>, <c>CaptureServerConnection</c>) — the ACP-specific capture fields
/// there (<c>AcpCallOrder</c>, <c>AcpSessionStartedCalls</c>, <c>AcpEventsCalls</c>,
/// <c>AcpEventsCallSignal</c>) let these tests assert exact call order deterministically instead of
/// guessing with <c>Task.Delay</c>, since the launch-time ACP wiring is fire-and-forget from
/// <c>HandleLaunchAgent</c> (must never stall the launch on a slow/blocked bind — see
/// <c>StartAcpForwardingAsync</c>'s remarks).
/// </summary>
[ParallelLimiter<SubprocessLimit>]
public class AgentOrchestratorAcpForwardingTests {
    // ── Bind ordering ───────────────────────────────────────────────────────────────────────────

    /// <summary>The start names where the session ran, which is what lets its owner's app resume it here once it ends.</summary>
    [Test]
    public async Task A_hosted_start_names_the_machine_daemon_and_store_it_ran_in() {
        using var repoPath = GitRepo.CreateWithCommit();

        var server        = new CaptureServerConnection();
        var cursorFactory = new SpyAcpHostedAgentRuntimeFactory();
        var config        = new DaemonConfig { Binaries = TestBinaries.None };

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [cursorFactory], sharedConfig: config
        );
        orch.AcpFinalDrainBudget = TimeSpan.FromMilliseconds(200);

        var machine = new MachineId(config.ConfigRoot).Get();

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-acp-recording", repoPath));
        await server.AcpEventsCallSignal.Reader.ReadAsync().AsTask().WaitAsync(WaitHarness.AcpHangGuard);

        AcpEventEnvelope start;
        lock (server.AcpCallOrder) start = server.AcpEventsCalls[0].Envelopes[0];

        await Assert.That(start.Kind).IsEqualTo(AcpEventKind.SessionStarted);
        await Assert.That(start.RecordingMachineId).IsEqualTo(machine);
        await Assert.That(start.RecordingDaemonName).IsEqualTo(config.Name);
        await Assert.That(start.RecordingConfigDir).IsNotNull().And.IsEqualTo(RecordingStore.Of(HarnessId.Cursor, null, orch.HarnessesForTest));
    }

    /// <summary>A bound session names the journal it is written to, whether it bound at start or by claiming its source
    /// before its first turn, so an agent that reopens the session later continues that journal.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_bound_session_names_its_journal(bool claimsSource) {
        using var repoPath = GitRepo.CreateWithCommit();

        var server        = new CaptureServerConnection();
        var cursorFactory = new SpyAcpHostedAgentRuntimeFactory(vendor: "cursor") { DeferFirstTurn = claimsSource };

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [cursorFactory]
        );
        orch.AcpFinalDrainBudget = TimeSpan.FromMilliseconds(200);

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-acp-journal", repoPath));
        await server.AcpEventsCallSignal.Reader.ReadAsync().AsTask().WaitAsync(WaitHarness.AcpHangGuard);

        var agent = orch.GetAgentForTest("agent-acp-journal")!;
        await Assert.That(TranscriptJournal.OfSession(orch.PidRecordRootForTest, ((IAcpTranscriptSource)agent.Runtime).AcpSessionId))
            .IsNotNull().And.IsEqualTo(agent.Journal!.Path);
    }

    [Test]
    public async Task Cursor_launch_binds_after_register_and_before_events_and_registers_the_binding() {
        using var repoPath = GitRepo.CreateWithCommit();

        var server        = new CaptureServerConnection();
        var ptyFactory    = new SpyPtyProcessFactory();
        var cursorFactory = new SpyAcpHostedAgentRuntimeFactory();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, ptyFactory, new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [cursorFactory]
        );
        orch.AcpFinalDrainBudget = TimeSpan.FromMilliseconds(200);

        var cmd = AgentOrchestratorHarness.NewCursorLaunch("agent-acp-bind", repoPath);

        await orch.HandleLaunchAgentForTest(cmd);

        // The launch-time ACP wiring (bind -> registerBinding -> buildEnvelope -> start
        // forwarder) is fire-and-forget from HandleLaunchAgent (must never stall a launch on a
        // slow bind) — wait deterministically for the first AcpSessionEvents call (always
        // SessionStarted@0) as proof the whole chain ran at least once.
        await server.AcpEventsCallSignal.Reader.ReadAsync().AsTask().WaitAsync(WaitHarness.AcpHangGuard);

        var registerIndex    = server.AcpCallOrder.IndexOf("register:agent-acp-bind");
        var bindIndex        = server.AcpCallOrder.IndexOf("bind:agent-acp-bind");
        var firstEventsIndex = server.AcpCallOrder.FindIndex(e => e.StartsWith("events:agent-acp-bind:", StringComparison.Ordinal));

        await Assert.That(registerIndex).IsGreaterThanOrEqualTo(0);
        await Assert.That(bindIndex).IsGreaterThan(registerIndex);
        await Assert.That(firstEventsIndex).IsGreaterThan(bindIndex);

        // A runtime holds its interactions until the bind settles; the server refuses them before it.
        await WaitHarness.PollUntilAsync(() => cursorFactory.LastRuntime!.ServerBindSettledCalls == 1);
        await Assert.That(cursorFactory.LastRuntime!.ServerBound).IsTrue();

        // RegisterAcpBinding was called: a reconnect re-bind (ReBindAcpSessionsAsync)
        // must re-invoke AcpSessionStarted for this agent — UnregisterAcpBinding is NOT
        // observable directly (non-virtual), so this is the indirect proof AcpServerConnectionTests
        // use for the same seam.
        var bindCallsBefore = server.AcpSessionStartedCalls.Count;
        await server.ReBindAcpSessionsAsync();
        await Assert.That(server.AcpSessionStartedCalls.Count).IsEqualTo(bindCallsBefore + 1);
        await Assert.That(server.AcpSessionStartedCalls[^1].AgentId).IsEqualTo("agent-acp-bind");
        await Assert.That(server.AcpSessionStartedCalls[^1].Vendor).IsEqualTo("cursor");
        await Assert.That(server.AcpSessionStartedCalls[^1].AcpSessionId).IsEqualTo(cursorFactory.LastRuntime!.AcpSessionId);

        await orch.HandleStopAgentForTest("agent-acp-bind");

    }

    /// <summary>A launch refused for its connection binds its transcript only once a registration takes the agent:
    /// the server refuses a bind from a connection it does not hold as the daemon's, and nothing would bind it again.</summary>
    [Test]
    public async Task A_launch_refused_for_its_connection_binds_once_a_registration_takes_it() {
        using var repoPath = GitRepo.CreateWithCommit();

        var server        = new CaptureServerConnection { RegistrationResponse = _ => new AgentRegisteredResponse(false, "not_a_daemon") };
        var cursorFactory = new SpyAcpHostedAgentRuntimeFactory();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [cursorFactory]
        );
        orch.AcpFinalDrainBudget = TimeSpan.FromMilliseconds(200);

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-acp-displaced", repoPath));

        int bindsWhileRefused;
        lock (server.AcpCallOrder) bindsWhileRefused = server.AcpSessionStartedCalls.Count;

        server.RegistrationResponse = null;
        await server.ReRegisterAgentsHook!();
        await server.AcpEventsCallSignal.Reader.ReadAsync().AsTask().WaitAsync(WaitHarness.AcpHangGuard);

        List<string> order;
        lock (server.AcpCallOrder) order = server.AcpCallOrder.Where(e => e is "register:agent-acp-displaced" or "bind:agent-acp-displaced").ToList();

        await Assert.That(bindsWhileRefused).IsEqualTo(0);
        await Assert.That(order).IsEquivalentTo(
            new[] { "register:agent-acp-displaced", "register:agent-acp-displaced", "bind:agent-acp-displaced" },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await WaitHarness.PollUntilAsync(() => cursorFactory.LastRuntime!.ServerBindSettledCalls == 1);
        await Assert.That(cursorFactory.LastRuntime!.ServerBound).IsTrue();

        await orch.HandleStopAgentForTest("agent-acp-displaced");
    }

    // ── Subagents ───────────────────────────────────────────────────────────────────────────────

    /// <summary>A subagent's last lines landing behind the session's end would reactivate it.</summary>
    [Test]
    public async Task Subagents_are_followed_from_the_bind_and_finished_before_the_session_ends() {
        using var repoPath = GitRepo.CreateWithCommit();

        var server        = new CaptureServerConnection();
        var cursorFactory = new SpyAcpHostedAgentRuntimeFactory();
        var subagents     = new SpySubagents(server);

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [cursorFactory], subagents: subagents
        );
        orch.AcpFinalDrainBudget = TimeSpan.FromMilliseconds(200);

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-acp-subs", repoPath));
        await WaitHarness.PollUntilAsync(() => cursorFactory.LastRuntime?.ServerBindSettledCalls == 1);

        await Assert.That(subagents.Started).IsEquivalentTo([("agent-acp-subs", "cursor", cursorFactory.LastRuntime!.AcpSessionId)]);

        await orch.HandleStopAgentForTest("agent-acp-subs");
        await WaitHarness.PollUntilAsync(() => { lock (server.AcpCallOrder) return server.AcpCallOrder.Any(e => e.StartsWith("endSession:", StringComparison.Ordinal)); });

        List<string> order;
        lock (server.AcpCallOrder) order = [.. server.AcpCallOrder];
        await Assert.That(order.IndexOf("subagents-finished")).IsGreaterThanOrEqualTo(0);
        await Assert.That(order.IndexOf("subagents-finished")).IsLessThan(order.FindIndex(e => e.StartsWith("endSession:", StringComparison.Ordinal)));
    }

    /// <summary>A start landing behind the teardown's last finish would leave a helper running for an agent that is gone.</summary>
    [Test]
    public async Task Subagents_whose_following_starts_after_the_agent_is_gone_are_finished_again() {
        using var repoPath = GitRepo.CreateWithCommit();

        var server        = new CaptureServerConnection();
        var cursorFactory = new SpyAcpHostedAgentRuntimeFactory();
        var subagents     = new SpySubagents(server);

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [cursorFactory], subagents: subagents
        );
        orch.AcpFinalDrainBudget = TimeSpan.FromMilliseconds(200);

        // Held, so the bind resumes off the launch lane and the teardown can overtake it, as it can in production.
        var bind = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.PendingAcpBindGate = bind;

        var overtaken = false;
        var finishesBeforeStart = 0;
        subagents.Starting = () => {
            _ = orch.HandleStopAgentForTest("agent-acp-late");
            overtaken           = SpinWait.SpinUntil(() => orch.GetAgentForTest("agent-acp-late") is null, TimeSpan.FromSeconds(20));
            finishesBeforeStart = Finishes();
        };

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-acp-late", repoPath));
        bind.SetResult();
        await WaitHarness.PollUntilAsync(() => subagents.Started.Count == 1);
        await Assert.That(overtaken).IsTrue();

        await WaitHarness.PollUntilAsync(() => Finishes() > finishesBeforeStart);

        int Finishes() { lock (server.AcpCallOrder) return server.AcpCallOrder.Count(e => e == "subagents-finished"); }
    }

    sealed class SpySubagents(CaptureServerConnection server) : IHostedSubagents {
        public List<(string, string, string)> Started  { get; } = [];
        public Action?                        Starting { get; set; }

        public void Start(string agentId, string vendor, string sessionId, string? model) {
            Starting?.Invoke();
            Started.Add((agentId, vendor, sessionId));
        }

        public Task FinishAgentAsync(string agentId, TimeSpan budget) {
            lock (server.AcpCallOrder) server.AcpCallOrder.Add("subagents-finished");

            return Task.CompletedTask;
        }
    }

    // ── Forwarding ──────────────────────────────────────────────────────────────────────────────

    /// <summary>The server attributes a hosted session to a repository only from what session_started
    /// names, since no hook runs inside a hosted agent.</summary>
    [Test]
    public async Task SessionStarted_names_the_repository_the_agent_runs_in() {
        using var repoPath = GitRepo.CreateWithCommit();
        repoPath.Do("remote", "add", "origin", "https://github.com/kurrent-io/widgets.git");

        var server        = new CaptureServerConnection();
        var cursorFactory = new SpyAcpHostedAgentRuntimeFactory();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [cursorFactory]
        );
        orch.AcpFinalDrainBudget = TimeSpan.FromMilliseconds(200);

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-acp-repo", repoPath));
        await server.AcpEventsCallSignal.Reader.ReadAsync().AsTask().WaitAsync(WaitHarness.AcpHangGuard);

        var started = server.AcpEventsCalls[0].Envelopes[0];
        await Assert.That(started.Kind).IsEqualTo(AcpEventKind.SessionStarted);
        await Assert.That(started.RepoOwner).IsEqualTo("kurrent-io");
        await Assert.That(started.RepoName).IsEqualTo("widgets");
        await Assert.That(started.RepoRemoteUrl).IsEqualTo("https://github.com/kurrent-io/widgets.git");

        await orch.HandleStopAgentForTest("agent-acp-repo");
    }

    [Test]
    public async Task Cursor_launch_forwards_SessionStarted_first_then_subsequent_envelopes_with_monotonic_seq() {
        using var repoPath = GitRepo.CreateWithCommit();

        var server        = new CaptureServerConnection();
        var ptyFactory    = new SpyPtyProcessFactory();
        var cursorFactory = new SpyAcpHostedAgentRuntimeFactory();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, ptyFactory, new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [cursorFactory]
        );
        orch.AcpFinalDrainBudget = TimeSpan.FromMilliseconds(200);

        var cmd = AgentOrchestratorHarness.NewCursorLaunch("agent-acp-forward", repoPath);

        await orch.HandleLaunchAgentForTest(cmd);

        var call1 = await server.AcpEventsCallSignal.Reader.ReadAsync().AsTask().WaitAsync(WaitHarness.AcpHangGuard);
        await Assert.That(call1).IsEqualTo(1);

        var firstBatch = server.AcpEventsCalls[0].Envelopes;
        await Assert.That(firstBatch.Length).IsEqualTo(1);
        await Assert.That(firstBatch[0].Kind).IsEqualTo(AcpEventKind.SessionStarted);
        await Assert.That(firstBatch[0].Seq).IsEqualTo(0);
        await Assert.That(firstBatch[0].RawSessionId).IsEqualTo(cursorFactory.LastRuntime!.AcpSessionId);

        // Mirrors the runtime's aggregator emitting a translated envelope mid-turn — the forwarder
        // must pick it up off the SAME channel and assign it the next monotonic seq.
        cursorFactory.LastRuntime.EnvelopesWriter.TryWrite(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "hello"));

        var call2 = await server.AcpEventsCallSignal.Reader.ReadAsync().AsTask().WaitAsync(WaitHarness.AcpHangGuard);
        await Assert.That(call2).IsEqualTo(2);

        var secondBatch = server.AcpEventsCalls[1].Envelopes;
        await Assert.That(secondBatch.Any(e => e is { Kind: AcpEventKind.AssistantText, Text: "hello" })).IsTrue();
        await Assert.That(secondBatch[0].Seq).IsEqualTo(1);

        await orch.HandleStopAgentForTest("agent-acp-forward");

    }

    // ── Teardown ordering (terminal ownership) ─────────────────────────────────────────────────

    [Test]
    public async Task Teardown_drains_the_transcript_before_ending_the_session_then_unregisters_the_binding() {
        using var repoPath = GitRepo.CreateWithCommit();

        var unregistered  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server        = new CaptureServerConnection { OnAgentUnregistered = () => unregistered.TrySetResult() };
        var ptyFactory    = new SpyPtyProcessFactory();
        var cursorFactory = new SpyAcpHostedAgentRuntimeFactory();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, ptyFactory, new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [cursorFactory]
        );
        orch.AcpFinalDrainBudget = TimeSpan.FromSeconds(2); // long enough that the gated send below is
                                                             // still observably pending at the check point

        var cmd = AgentOrchestratorHarness.NewCursorLaunch("agent-acp-teardown", repoPath);

        await orch.HandleLaunchAgentForTest(cmd);
        await server.AcpEventsCallSignal.Reader.ReadAsync().AsTask().WaitAsync(WaitHarness.AcpHangGuard); // SessionStarted@0

        // Gate the NEXT AcpSessionEvents call (the trailing "final words" send) so its
        // completion is entirely test-controlled, rather than racing CleanupAgentAsync's own
        // (unrelated) later dispose/worktree-removal steps — that race would let this test pass
        // even without the ordering guarantee actually wired up.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.PendingAcpEventsGate = gate;

        var runtime = cursorFactory.LastRuntime!;
        runtime.EnvelopesWriter.TryWrite(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "final words"));

        // Ends the process (releases ReadOutputAsync -> FinalizeAgentRunAsync). HandleStopAgent
        // itself never touches ACP forwarding, so it returns promptly regardless of the gate.
        await orch.HandleStopAgentForTest(cmd.AgentId).WaitAsync(WaitHarness.AcpHangGuard);

        // Give FinalizeAgentRunAsync a moment to reach (and block inside) the gated send.
        await Task.Delay(TimeSpan.FromMilliseconds(150));

        // While the drain is still gated, EndAgentSession must NOT have been called yet — the
        // load-bearing ordering guarantee (drain-before-finalize).
        await Assert.That(server.AcpCallOrder).DoesNotContain($"endSession:{cmd.AgentId}");
        await Assert.That(unregistered.Task.IsCompleted).IsFalse();

        // Release the gate: the drain completes comfortably inside its 2s budget.
        gate.TrySetResult();

        await unregistered.Task.WaitAsync(WaitHarness.AcpHangGuard);

        // The runtime was disposed (completing the transcript channel) as part of the drain.
        await Assert.That(runtime.DisposeCount).IsGreaterThanOrEqualTo(1);

        // The trailing envelope reached the server — the bounded drain actually drained it.
        await Assert.That(server.AcpEventsCalls.SelectMany(c => c.Envelopes).Any(e => e.Text == "final words")).IsTrue();

        // Ordering: every events call precedes EndAgentSession.
        var lastEventsIndex = server.AcpCallOrder.FindLastIndex(e => e.StartsWith("events:", StringComparison.Ordinal));
        var endSessionIndex = server.AcpCallOrder.IndexOf($"endSession:{cmd.AgentId}");

        await Assert.That(lastEventsIndex).IsGreaterThanOrEqualTo(0);
        await Assert.That(endSessionIndex).IsGreaterThan(lastEventsIndex);

        // UnregisterAcpBinding ran (non-virtual — verified indirectly, same as AcpServerConnectionTests):
        // a reconnect re-bind no longer touches this now-dead agent.
        var bindCallsBefore = server.AcpSessionStartedCalls.Count;
        await server.ReBindAcpSessionsAsync();
        await Assert.That(server.AcpSessionStartedCalls.Count).IsEqualTo(bindCallsBefore);

    }

    [Test]
    public async Task Teardown_proceeds_to_EndAgentSession_within_the_budget_even_if_the_drain_never_completes() {
        using var repoPath = GitRepo.CreateWithCommit();
        using var neverRecovers = new CancellationTokenSource();

        try {
            var unregistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var server = new CaptureServerConnection {
                OnAgentUnregistered = () => unregistered.TrySetResult(),
                AcpEventsBlockUntil = neverRecovers // every AcpSessionEvents call (incl. SessionStarted@0) hangs
            };
            var ptyFactory    = new SpyPtyProcessFactory();
            var cursorFactory = new SpyAcpHostedAgentRuntimeFactory();

            await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
                server, ptyFactory, new Dictionary<string, IHostedAgentLauncher>(),
                allowedRepoPath: repoPath, extraRuntimeFactories: [cursorFactory]
            );
            var budget = TimeSpan.FromMilliseconds(300);
            orch.AcpFinalDrainBudget = budget; // must NOT wait the real 5s default

            var cmd = AgentOrchestratorHarness.NewCursorLaunch("agent-acp-hang", repoPath);

            await orch.HandleLaunchAgentForTest(cmd);

            // Give the fire-and-forget bind + forwarder start a moment to actually begin its (now
            // permanently blocked) first send before ending the agent.
            await Task.Delay(TimeSpan.FromMilliseconds(100));

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            await orch.HandleStopAgentForTest(cmd.AgentId).WaitAsync(WaitHarness.AcpHangGuard);

            // The bounded drain gives up after ~budget; EndAgentSession must still run promptly —
            // proving the permanently-hung send never pinned teardown (the load-bearing guarantee
            // this whole mechanism exists to protect).
            await unregistered.Task.WaitAsync(WaitHarness.AcpHangGuard);
            stopwatch.Stop();

            // Timing is the discriminator: too fast (well under the budget) would mean no drain was
            // even attempted; hanging past AcpHangGuard above would already have failed the test —
            // asserting a FLOOR close to the budget proves an actual bounded wait happened, not that
            // teardown just skipped the drain outright.
            await Assert.That(stopwatch.Elapsed).IsGreaterThanOrEqualTo(budget - TimeSpan.FromMilliseconds(100));

            await Assert.That(server.AcpCallOrder).Contains($"endSession:{cmd.AgentId}");
        } finally {
            neverRecovers.Cancel(); // release the still-blocked background send so nothing leaks past the test
        }
    }

    /// <summary>The redaction below never succeeds, so only the stop ending the hold before the forwarder's final
    /// drain lets the held envelope, withheld, and the one behind it reach the server inside the budget.</summary>
    [Test]
    public async Task An_envelope_held_for_redaction_at_stop_is_withheld_in_time_for_the_final_drain() {
        const string token = "ghp_0123456789abcdefghij";
        using var repoPath = GitRepo.CreateWithCommit();

        var unregistered  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held          = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server        = new CaptureServerConnection { OnAgentUnregistered = () => unregistered.TrySetResult() };
        var cursorFactory = new SpyAcpHostedAgentRuntimeFactory();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [cursorFactory]
        );
        // Without the stop the hold never ends, whatever the budget, so a generous one costs a passing run nothing.
        orch.AcpFinalDrainBudget = BoundedWait.Deadline;
        orch.TranscriptRedaction = (e, _) => {
            if (e.ToolResult?.Contains(token, StringComparison.Ordinal) != true) return e;
            held.TrySetResult();
            return null;
        };

        var cmd = AgentOrchestratorHarness.NewCursorLaunch("agent-acp-held", repoPath);
        await orch.HandleLaunchAgentForTest(cmd);
        await server.AcpEventsCallSignal.Reader.ReadAsync().AsTask().WaitAsync(WaitHarness.AcpHangGuard); // SessionStarted@0

        var runtime = cursorFactory.LastRuntime!;
        runtime.EnvelopesWriter.TryWrite(new AcpEventEnvelope(Kind: AcpEventKind.ToolResult, ToolResult: $"cat .env: {token}"));
        runtime.EnvelopesWriter.TryWrite(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "after the hold"));
        await held.Task.WaitAsync(WaitHarness.AcpHangGuard);

        await orch.HandleStopAgentForTest(cmd.AgentId).WaitAsync(WaitHarness.AcpHangGuard);
        await unregistered.Task.WaitAsync(WaitHarness.AcpHangGuard);

        var sent = server.AcpEventsCalls.SelectMany(c => c.Envelopes).Where(e => e.Kind != AcpEventKind.SessionStarted).ToList();

        await Assert.That(sent.Select(e => e.ToolResult ?? e.Text).ToList()).IsEquivalentTo(
            new string?[] { SecretRedactor.RedactedMarker, "after the hold" }, CollectionOrdering.Matching);
    }

    // ── Per-agent CTS ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// A drain that misses its budget must not leave the forwarder's <c>RunTask</c> running
    /// forever in the background. The per-agent CTS created at launch is cancelled specifically on
    /// drain-timeout (<c>AgentOrchestrator.FinalDrainAcpTranscriptAsync</c>) — this test proves
    /// that cancellation actually reaches the forwarder's blocked send (via
    /// <c>SendAcpEventsAsync</c>'s <c>ct</c> parameter, which the test double honors like a real
    /// hub invoke would) so <c>RunTask</c> completes ON ITS OWN, without the test manually releasing
    /// the block the way the (unrelated) budget test above has to.
    /// </summary>
    [Test]
    public async Task Drain_timeout_cancels_the_forwarder_so_its_RunTask_completes_without_leaking() {
        using var repoPath = GitRepo.CreateWithCommit();
        using var neverRecovers = new CancellationTokenSource();

        try {
            var unregistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var server = new CaptureServerConnection {
                OnAgentUnregistered = () => unregistered.TrySetResult(),
                AcpEventsBlockUntil = neverRecovers // every AcpSessionEvents call hangs until cancelled
            };
            var ptyFactory    = new SpyPtyProcessFactory();
            var cursorFactory = new SpyAcpHostedAgentRuntimeFactory();

            await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
                server, ptyFactory, new Dictionary<string, IHostedAgentLauncher>(),
                allowedRepoPath: repoPath, extraRuntimeFactories: [cursorFactory]
            );
            var budget = TimeSpan.FromMilliseconds(300);
            orch.AcpFinalDrainBudget = budget; // must NOT wait the real 5s default

            var cmd = AgentOrchestratorHarness.NewCursorLaunch("agent-acp-cancel-on-timeout", repoPath);

            await orch.HandleLaunchAgentForTest(cmd);

            // Give the fire-and-forget bind + forwarder start a moment to actually begin its (now
            // permanently blocked) first send before ending the agent.
            await Task.Delay(TimeSpan.FromMilliseconds(100));

            var forwarderHandle = orch.GetAgentForTest(cmd.AgentId)!.AcpForwarder!;

            await orch.HandleStopAgentForTest(cmd.AgentId).WaitAsync(WaitHarness.AcpHangGuard);
            await unregistered.Task.WaitAsync(WaitHarness.AcpHangGuard);

            // The crux: cancelling the per-agent CTS on drain-timeout must actually reach
            // the forwarder's in-flight send and unwind it — RunTask completes on its own, with NO
            // help from this test (contrast the budget test above, which has to Cancel() its own
            // blockCts in a `finally` to avoid leaking the background task).
            await forwarderHandle.RunTask.WaitAsync(WaitHarness.AcpHangGuard);
        } finally {
            neverRecovers.Cancel(); // belt-and-suspenders — a no-op if the fix already released it
        }
    }

    /// <summary>
    /// The bind-vs-finalize stale-binding race. <c>AcpSessionStartedAsync</c>'s
    /// <c>ConnectionRetry</c> gating can block across a reconnect outage; if the agent's WHOLE
    /// lifecycle (launch → exit → finalize → cleanup) runs to completion while that bind is still
    /// in flight, the late bind resolving afterwards must NOT register a binding for the now-dead
    /// agent — <c>AgentOrchestrator.StartAcpForwardingAsync</c>'s liveness check (per-agent
    /// CTS cancelled + <c>agent</c> no longer tracked) must abort before ever reaching
    /// <c>RegisterAcpBinding</c>, and the finalizer's own unconditional
    /// <c>UnregisterAcpBinding(agent.Id)</c> must leave nothing registered even if it ran first.
    /// </summary>
    [Test]
    public async Task Agent_finalized_before_the_bind_completes_registers_no_binding_for_the_late_bind() {
        using var repoPath = GitRepo.CreateWithCommit();

        var unregistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server        = new CaptureServerConnection { OnAgentUnregistered = () => unregistered.TrySetResult() };
        var ptyFactory    = new SpyPtyProcessFactory();
        var cursorFactory = new SpyAcpHostedAgentRuntimeFactory();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, ptyFactory, new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [cursorFactory]
        );
        orch.AcpFinalDrainBudget = TimeSpan.FromMilliseconds(200);

        // Gate the bind call so it's still pending when the agent finalizes — models the launch
        // racing a reconnect outage that outlasts the agent's whole lifetime.
        var bindGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.PendingAcpBindGate = bindGate;

        var cmd = AgentOrchestratorHarness.NewCursorLaunch("agent-acp-stale-bind", repoPath);

        await orch.HandleLaunchAgentForTest(cmd);

        // The bind call has actually been ISSUED (recorded before the gate await) — give it a
        // moment, then confirm it landed and is now gated/pending.
        await Task.Delay(TimeSpan.FromMilliseconds(150));
        await Assert.That(server.AcpSessionStartedCalls.Count(c => c.AgentId == cmd.AgentId)).IsEqualTo(1);
        await Assert.That(orch.GetAgentForTest(cmd.AgentId)!.AcpForwarder).IsNull(); // bind hasn't resolved yet

        // Run the agent's WHOLE lifecycle to completion WHILE the bind is still pending.
        await orch.HandleStopAgentForTest(cmd.AgentId).WaitAsync(WaitHarness.AcpHangGuard);
        await unregistered.Task.WaitAsync(WaitHarness.AcpHangGuard);
        await Assert.That(orch.GetAgentForTest(cmd.AgentId)).IsNull(); // CleanupAgentAsync removed it

        // NOW the late bind "succeeds" server-side.
        bindGate.TrySetResult();

        // Give the late setup task a moment to resume past the bind and reach its liveness check.
        await Task.Delay(TimeSpan.FromMilliseconds(150));

        // The liveness check must have aborted BEFORE RegisterAcpBinding — a reconnect re-bind
        // must never see this dead agent (proof no binding leaked, whether from the late setup
        // OR from the finalizer running before the bind resolved).
        var bindCallsBefore = server.AcpSessionStartedCalls.Count;
        await server.ReBindAcpSessionsAsync();
        await Assert.That(server.AcpSessionStartedCalls.Count).IsEqualTo(bindCallsBefore);

    }

    // ── PTY unaffected ───────────────────────────────────────────────────────────────────────────

    [Test]
    public async Task Claude_launch_never_touches_the_Acp_hub_methods() {
        using var repoPath = GitRepo.CreateWithCommit();

        // A PTY that stays "running" (ReadOutputAsync blocks) until stopped — keeps the agent
        // alive long enough to assert AgentInstance.AcpForwarder without racing the (fast, fire-
        // and-forget) finalize/cleanup path a StubPtyProcess's instant exit would otherwise win.
        var terminated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server      = new CaptureServerConnection();
        var ptyFactory  = new FixedPtyProcessFactory(new TerminateSignalingPtyProcess(terminated));
        var claudeSpy   = new SpyHostedAgentLauncher("claude", cliPath: "spy-claude");
        var launchers   = new Dictionary<string, IHostedAgentLauncher> { ["claude"] = claudeSpy };

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(server, ptyFactory, launchers, allowedRepoPath: repoPath);

        var cmd = new LaunchAgentCommand(
            AgentId: "agent-pty-unaffected",
            Prompt: "go",
            Model: "opus",
            Effort: null,
            RepoPath: repoPath,
            Tools: null,
            AttachmentIds: null,
            Vendor: "claude"
        );

        await orch.HandleLaunchAgentForTest(cmd);

        // Let any fire-and-forget ACP wiring run, if it were (incorrectly) triggered for a PTY
        // agent — HostedRuntimeStart.Transcript is null for the PTY factory, so it never should.
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        await Assert.That(server.AcpSessionStartedCalls).IsEmpty();
        await Assert.That(server.AcpEventsCalls).IsEmpty();
        await Assert.That(orch.GetAgentForTest(cmd.AgentId)!.AcpForwarder).IsNull();

        await orch.HandleStopAgentForTest(cmd.AgentId);

    }

    // ── Failure isolation ──────────────────────────────────────────────────────────────────────

    [Test]
    public async Task Forwarder_fault_does_not_crash_the_agent_or_the_orchestrator() {
        using var repoPath = GitRepo.CreateWithCommit();

        var server        = new CaptureServerConnection();
        var ptyFactory    = new SpyPtyProcessFactory();
        var cursorFactory = new SpyAcpHostedAgentRuntimeFactory();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, ptyFactory, new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [cursorFactory]
        );
        orch.AcpFinalDrainBudget = TimeSpan.FromMilliseconds(200);

        var cmd = AgentOrchestratorHarness.NewCursorLaunch("agent-acp-fault", repoPath);

        await orch.HandleLaunchAgentForTest(cmd);
        await server.AcpEventsCallSignal.Reader.ReadAsync().AsTask().WaitAsync(WaitHarness.AcpHangGuard); // SessionStarted@0

        var agent           = orch.GetAgentForTest(cmd.AgentId)!;
        var forwarderHandle = agent.AcpForwarder!;

        // Simulate a translate/forward bug escaping into the forwarder loop: fault the
        // transcript channel itself. This escapes RunAsync's own top-level try (which only
        // absorbs ITS OWN cancellation) — exactly the shape ForwardAcpTranscriptAsync's outer
        // catch exists for.
        cursorFactory.LastRuntime!.EnvelopesWriter.TryComplete(new InvalidOperationException("simulated translate/forward bug"));

        // The wrapped run task must complete SUCCESSFULLY (not faulted) — proving the fault
        // never escaped to crash the agent or the daemon.
        await forwarderHandle.RunTask.WaitAsync(WaitHarness.AcpHangGuard);

        // The orchestrator itself is unaffected — the still-live agent can still be stopped
        // cleanly afterwards.
        await orch.HandleStopAgentForTest(cmd.AgentId).WaitAsync(WaitHarness.AcpHangGuard);

    }

    // ── Test doubles ─────────────────────────────────────────────────────

}
