using System.Collections.Concurrent;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Resume;
using Capacitor.Cli.Daemon.Harness.Antigravity;
using Capacitor.Cli.Daemon.Harness.Pi;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity;
using Capacitor.Cli.Daemon.Tests.Unit.Harness.Pi;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Capacitor.Cli.Daemon.Tests.Unit.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness;

/// <summary>A daemon restart resumes a hosted agent through its vendor's real factory and runtime, against a server
/// that already holds the session's events and drops any numbered at or below its cursor.</summary>
public class ReopenedResumeRecordingTests {
    [TempDir] public required TempDir Tmp { get; init; }

    const string AgentId   = "resumed-agent-1";
    const long   HighWater = 41;

    /// <summary>One vendor's real factory over a fake child: the first turn it was given, whether the server had
    /// recorded an event of the session when it went out, and the session the launch reopened.</summary>
    sealed class Rig {
        public required IHostedAgentRuntimeFactory Factory;
        public required string                     Vendor;
        public required string                     VendorSession;
        public required Action                     Prepare;
        public readonly ConcurrentQueue<(string Prompt, bool AfterARecordedEvent)> Turns = new();
        public Func<string?> ReopenedSession = () => null;
        public string        Home = "";
    }

    static bool Recorded(CaptureServerConnection server) {
        lock (server.AcpCallOrder) return server.AcpEventsCalls.Any(c => c.Envelopes.Length > 0);
    }

    static string? After(IList<string> argv, string flag) => argv.IndexOf(flag) is >= 0 and var i ? argv[i + 1] : null;

    static Rig Agy(CaptureServerConnection server, DaemonConfig config, Func<Task>? beforeTurn = null, FakeTurn turn = FakeTurn.Normal) {
        Rig rig = null!;
        rig = new Rig {
            Vendor = "antigravity", VendorSession = AntigravityRuntimeFakes.FixedConversationId,
            Factory = new AntigravityHostedAgentRuntimeFactory(
                config, NullLoggerFactory.Instance, TimeProvider.System,
                turnSource: async (spawn, _) => {
                    rig.ReopenedSession = () => After(spawn.Psi.ArgumentList, "--conversation");
                    rig.Turns.Enqueue((spawn.Prompt, Recorded(server)));
                    if (beforeTurn is not null) await beforeTurn();

                    return new FakeAgyTurnProcess(turn, AntigravityRuntimeFakes.FixedConversationId);
                },
                binaryExists: _ => true, resolveVersion: _ => "1.1.10", macHost: false, windowsHost: false),
            Prepare = () => {
                AntigravityHostedAgentRuntimeFactory.VersionStoreFor(config).Affirm("1.1.10");
                var stateDir = AntigravityHostedAgentRuntimeFactory.ReviewerStateDir(config);
                rig.Home = AntigravityReviewerHome.CreateAt(stateDir, AntigravityAgentHome.PathFor(stateDir, AgentId), [], false, reuse: false);
            }
        };

        return rig;
    }

    static Rig Pi(CaptureServerConnection server, DaemonConfig config) {
        Rig rig = null!;
        rig = new Rig {
            Vendor = "pi", VendorSession = PiRpcRuntimeFakes.PiSessionId, Prepare = () => { },
            Factory = new PiRpcHostedAgentRuntimeFactory(
                config, NullLoggerFactory.Instance, TimeProvider.System,
                processSource: (psi, _) => {
                    rig.ReopenedSession = () => After(psi.ArgumentList, "--session");
                    var process = new FakePiRpcProcess();
                    process.OnWrite = line => {
                        if (line.Contains("\"type\":\"prompt\"", StringComparison.Ordinal)) rig.Turns.Enqueue((line, Recorded(server)));
                    };

                    return Task.FromResult<IPiRpcProcess>(process);
                },
                binaryExists: _ => true)
        };

        return rig;
    }

    (AgentOrchestrator Orch, CaptureServerConnection Server, Rig Rig) Build(
            string vendor, TimeSpan readinessWindow, Func<Task>? beforeTurn = null, FakeTurn turn = FakeTurn.Normal,
            int launchTimeoutSeconds = 30, string? repo = null, bool refused = false) {
        var server = new CaptureServerConnection {
            AcpEventsAckOverride = batch => batch.Length == 0 ? new AcpBatchAck(HighWater, HighWater) : new AcpBatchAck(batch[^1].Seq, batch[^1].Seq),
            RegistrationResponse = id => refused && id == AgentId ? new AgentRegisteredResponse(false, "recorded_failure") : null
        };
        var config = new DaemonConfig {
            Binaries = TestBinaries.None, AntigravityPath = "agy", PiPath = "pi", DaemonEpoch = "epoch-2",
            AntigravityReviewerLaunchTimeoutSeconds = launchTimeoutSeconds, AntigravityReviewerTurnTimeoutSeconds = 30
        };
        var rig  = vendor == "pi" ? Pi(server, config) : Agy(server, config, beforeTurn, turn);
        repo ??= Tmp.CreateDir("repo");
        var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repo, extraRuntimeFactories: [rig.Factory], sharedConfig: config,
            configure: c => {
                c.InstanceId            = "instance-now";
                c.ResumeReadinessWindow = readinessWindow;
            });

        rig.Prepare();
        orch.ResumeLedger!.Write(Entry(repo, rig));

        return (orch, server, rig);
    }

    /// <summary>The resumed session is a reopened transcript: the forwarder numbers from the server's cursor, so no
    /// event falls at or below its high-water, and sends no second session start. The nudge reaches the vendor only
    /// once the server has recorded an event of the session, in the session the resume reopened.</summary>
    [Test]
    [Arguments("antigravity")]
    [Arguments("pi")]
    public async Task A_resumed_session_is_recorded_past_the_servers_high_water_and_its_first_turn_waits_for_it(string vendor) {
        // A resume not accepted within the window goes on under a new id with a new transcript, so a short one fails on a
        // loaded host. The turn goes out on acceptance, so nothing waits the window out.
        var (orch, server, rig) = Build(vendor, TimeSpan.FromMinutes(2));
        await using var _ = orch;
        using var boot = new CancellationTokenSource();

        orch.LoadResumeLedger();
        var resume = orch.ResumeOnBootAsync(boot.Token);
        await WaitHarness.PollUntilAsync(() => !rig.Turns.IsEmpty);

        List<AcpEventEnvelope> sent;
        lock (server.AcpCallOrder) sent = [.. server.AcpEventsCalls.SelectMany(c => c.Envelopes)];
        await Assert.That(server.AcpEventsCalls[0].Envelopes).IsEmpty();
        await Assert.That(sent.Select(e => e.Seq).Min()).IsEqualTo(HighWater + 1);
        await Assert.That(sent[0].Kind).IsEqualTo(AcpEventKind.SystemNote);
        await Assert.That(sent.Any(e => e.Kind == AcpEventKind.SessionStarted)).IsFalse();

        var (prompt, afterARecordedEvent) = rig.Turns.Single();
        await Assert.That(afterARecordedEvent).IsTrue();
        await Assert.That(prompt).Contains("This session was interrupted by a kcap daemon restart");
        await Assert.That(rig.ReopenedSession()).IsEqualTo(rig.VendorSession);
        await Assert.That(orch.GetAgentForTest(AgentId)).IsNotNull();

        await boot.CancelAsync();
        await resume.WithinDeadlineAsync("the resume to stop");
    }

    /// <summary>agy proves a reopen only with its first turn, which can land after the readiness window. A reopen
    /// that fails then still fails the resume, so the agent continues under a new id and keeps its entry and home,
    /// rather than ending as an ordinary exit.</summary>
    [Test]
    public async Task An_agy_reopen_that_fails_after_the_readiness_window_fails_the_resume() {
        var window = TimeSpan.FromMilliseconds(300);
        var (orch, _, rig) = Build("antigravity", window, beforeTurn: () => Task.Delay(window * 3), turn: FakeTurn.ChangedConversationId);
        await using var _ = orch;
        var continued = new ConcurrentQueue<string>();
        orch.ContinueEntry = (_, reason, _) => {
            continued.Enqueue(reason);
            return Task.FromResult(ResumeOutcome.Interrupted);
        };

        orch.LoadResumeLedger();
        await orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(continued).IsEquivalentTo(["runtime_exited"]);
        await Assert.That(orch.ResumeLedger!.TryRead(AgentId)).IsNotNull();
        await Assert.That(Directory.Exists(rig.Home)).IsTrue();
    }

    /// <summary>A vendor that never proves its reopen holds the resume no longer than the vendor's launch deadline:
    /// then the resume fails and the agent continues under a new id.</summary>
    [Test]
    public async Task A_reopen_never_proven_within_its_bound_fails_the_resume() {
        var (orch, _, _) = Build("antigravity", TimeSpan.FromMilliseconds(300), beforeTurn: () => Task.Delay(TimeSpan.FromSeconds(6)),
            launchTimeoutSeconds: 1);
        await using var _ = orch;
        var continued = new ConcurrentQueue<string>();
        orch.ContinueEntry = (_, reason, _) => {
            continued.Enqueue(reason);
            return Task.FromResult(ResumeOutcome.Interrupted);
        };

        orch.LoadResumeLedger();
        await orch.ResumeOnBootAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(continued).IsEquivalentTo(["runtime_exited"]);
    }

    /// <summary>A launch that reopens a session the server then refuses to register records nothing and keeps
    /// running, so its held first turn is let go rather than held for an acceptance that never comes.</summary>
    [Test]
    [Arguments("antigravity")]
    [Arguments("pi")]
    public async Task A_reopening_launch_whose_registration_is_refused_still_runs_its_first_turn(string vendor) {
        using var git = GitRepo.CreateWithCommit();
        var (orch, _, rig) = Build(vendor, TimeSpan.FromSeconds(3), repo: git.Path, refused: true);
        await using var _ = orch;

        await orch.HandleLaunchAgentForTest(new LaunchAgentCommand(
            AgentId: AgentId, Prompt: "carry on", Model: "default", Effort: null, RepoPath: git.Path,
            Tools: null, AttachmentIds: null, Vendor: rig.Vendor) { ResumeSessionId = rig.VendorSession });

        await WaitHarness.PollUntilAsync(() => !rig.Turns.IsEmpty);
        await Assert.That(rig.ReopenedSession()).IsEqualTo(rig.VendorSession);
    }

    ResumeLedgerEntry Entry(string repo, Rig rig) {
        var stamp  = TimeProvider.System.GetUtcNow();
        var launch = new ResumeLaunchDescriptor(
            Prompt: "build the thing", Model: null, Effort: null, RepoPath: repo,
            WorktreePath: Tmp.CreateDir("wt"), Work: WorkLocation.OwnedWorktree,
            GitRelativeCwd: null, SandboxPolicy: null, ApprovalPolicy: null, PermissionPreset: null,
            McpConfigPath: null, Title: "the thing", IsPrivate: false, Origin: "server",
            RequesterUserId: "user-1", RequesterDisplay: "User One", ConsentSource: "default",
            ConsentAt: stamp.ToString("O"), FlowRunId: null, FlowRole: null,
            WorktreeBranch: null, WorktreeIsStandalone: false, WorktreeSourceRepo: repo);

        return new ResumeLedgerEntry(
            ResumeLedgerEntry.CurrentSchemaVersion, AgentId, "daemon-1", stamp, stamp, rig.Vendor, "pty",
            "session-1", rig.VendorSession, launch, ResumeState.Resuming, Attempts: 0, LastError: null,
            PredecessorInstanceId: "instance-old", ResumingAt: stamp, DaemonInstanceId: null);
    }
}
