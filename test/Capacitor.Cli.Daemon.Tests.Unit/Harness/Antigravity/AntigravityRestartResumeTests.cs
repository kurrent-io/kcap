using System.Collections.Concurrent;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Resume;
using Capacitor.Cli.Daemon.Harness.Antigravity;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Capacitor.Cli.Daemon.Tests.Unit.Services;
using Microsoft.Extensions.Logging.Abstractions;
using static Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity.AntigravityRuntimeFakes;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity;

/// <summary>A daemon restart resumes a hosted agy agent through the real factory and runtime, against a server
/// that already holds the session's events.</summary>
public class AntigravityRestartResumeTests {
    [TempDir] public required TempDir Tmp { get; init; }

    const string AgentId = "agy-agent-1";

    /// <summary>The server's cursor for the session: it drops any event numbered at or below it.</summary>
    const long HighWater = 41;

    /// <summary>The resumed session is a reopened transcript: the forwarder numbers from the server's cursor, so
    /// nothing falls at or below its high-water, and sends no second session start. The nudge's turn reaches agy
    /// only once the server has recorded an event of the session, and it reopens the same conversation.</summary>
    [Test]
    public async Task A_resumed_agy_session_is_recorded_past_the_servers_high_water_and_its_turn_waits_for_it() {
        var server = new CaptureServerConnection {
            AcpEventsAckOverride = batch => batch.Length == 0 ? new AcpBatchAck(HighWater, HighWater) : new AcpBatchAck(batch[^1].Seq, batch[^1].Seq)
        };
        var config = new DaemonConfig {
            Binaries = TestBinaries.None, AntigravityPath = "agy", DaemonEpoch = "epoch-2",
            AntigravityReviewerLaunchTimeoutSeconds = 30, AntigravityReviewerTurnTimeoutSeconds = 30
        };
        var spawns = new ConcurrentQueue<(AgyTurnSpawn Spawn, bool AfterARecordedEvent)>();
        var factory = new AntigravityHostedAgentRuntimeFactory(
            config, NullLoggerFactory.Instance, TimeProvider.System,
            turnSource: (spawn, _) => {
                bool recorded;
                lock (server.AcpCallOrder) recorded = server.AcpEventsCalls.Any(c => c.Envelopes.Length > 0);
                spawns.Enqueue((spawn, recorded));

                return Task.FromResult<IAgyTurnProcess>(new FakeAgyTurnProcess(FakeTurn.Normal, FixedConversationId));
            },
            binaryExists: _ => true, resolveVersion: _ => "1.1.10", macHost: false, windowsHost: false);
        var repo = Tmp.CreateDir("repo");
        var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repo, extraRuntimeFactories: [factory], sharedConfig: config,
            configure: c => {
                c.InstanceId            = "instance-now";
                c.ResumeReadinessWindow = TimeSpan.FromSeconds(3);
            });
        await using var _ = orch;

        AntigravityHostedAgentRuntimeFactory.VersionStoreFor(config).Affirm("1.1.10");
        var stateDir = AntigravityHostedAgentRuntimeFactory.ReviewerStateDir(config);
        AntigravityReviewerHome.CreateAt(stateDir, AntigravityAgentHome.PathFor(stateDir, AgentId), [], false, reuse: false);
        orch.ResumeLedger!.Write(Entry(repo));

        orch.LoadResumeLedger();
        await orch.ResumeOnBootAsync(CancellationToken.None);
        await WaitHarness.PollUntilAsync(() => SentEvents(server).Any(e => e.Kind == AcpEventKind.UserMessage));

        var sent = SentEvents(server);
        await Assert.That(server.AcpEventsCalls[0].Envelopes).IsEmpty();
        await Assert.That(sent.Select(e => e.Seq).Min()).IsEqualTo(HighWater + 1);
        await Assert.That(sent[0].Kind).IsEqualTo(AcpEventKind.SystemNote);
        await Assert.That(sent.Any(e => e.Kind == AcpEventKind.SessionStarted)).IsFalse();

        var (turn, afterARecordedEvent) = spawns.Single();
        await Assert.That(afterARecordedEvent).IsTrue();
        await Assert.That(turn.Prompt).StartsWith("This session was interrupted by a kcap daemon restart");
        var i = turn.Psi.ArgumentList.IndexOf("--conversation");
        await Assert.That(turn.Psi.ArgumentList[i + 1]).IsEqualTo(FixedConversationId);
        await Assert.That(orch.GetAgentForTest(AgentId)).IsNotNull();
    }

    static List<AcpEventEnvelope> SentEvents(CaptureServerConnection server) {
        lock (server.AcpCallOrder) return [.. server.AcpEventsCalls.SelectMany(c => c.Envelopes)];
    }

    ResumeLedgerEntry Entry(string repo) {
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
            ResumeLedgerEntry.CurrentSchemaVersion, AgentId, "daemon-1", stamp, stamp, "antigravity", "pty",
            "session-1", FixedConversationId, launch, ResumeState.Resuming, Attempts: 0, LastError: null,
            PredecessorInstanceId: "instance-old", ResumingAt: stamp, DaemonInstanceId: null);
    }
}
