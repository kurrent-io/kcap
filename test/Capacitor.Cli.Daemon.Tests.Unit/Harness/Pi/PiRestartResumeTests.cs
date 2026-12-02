using System.Collections.Concurrent;
using System.Diagnostics;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Resume;
using Capacitor.Cli.Daemon.Harness.Pi;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Capacitor.Cli.Daemon.Tests.Unit.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Pi;

/// <summary>A daemon restart resumes a hosted Pi agent through the real factory and runtime, against a server that
/// already holds the session's events.</summary>
public class PiRestartResumeTests {
    [TempDir] public required TempDir Tmp { get; init; }

    const string AgentId = "pi-agent-1";

    /// <summary>The server's cursor for the session: it drops any event numbered at or below it.</summary>
    const long HighWater = 41;

    /// <summary>The resumed session is a reopened transcript: the forwarder numbers from the server's cursor, so
    /// nothing falls at or below its high-water, and sends no second session start. The nudge reaches Pi only once
    /// the server has recorded an event of the session, in the session the resume reopened.</summary>
    [Test]
    public async Task A_resumed_pi_session_is_recorded_past_the_servers_high_water_and_its_prompt_waits_for_it() {
        var server = new CaptureServerConnection {
            AcpEventsAckOverride = batch => batch.Length == 0 ? new AcpBatchAck(HighWater, HighWater) : new AcpBatchAck(batch[^1].Seq, batch[^1].Seq)
        };
        var prompts = new ConcurrentQueue<(string Line, bool AfterARecordedEvent)>();
        ProcessStartInfo? launched = null;
        var config = new DaemonConfig { Binaries = TestBinaries.None, PiPath = "pi" };
        var factory = new PiRpcHostedAgentRuntimeFactory(
            config, NullLoggerFactory.Instance, TimeProvider.System,
            processSource: (psi, _) => {
                launched = psi;
                var process = new FakePiRpcProcess();
                process.OnWrite = line => {
                    if (!line.Contains("\"type\":\"prompt\"", StringComparison.Ordinal)) return;

                    lock (server.AcpCallOrder) prompts.Enqueue((line, server.AcpEventsCalls.Any(c => c.Envelopes.Length > 0)));
                };

                return Task.FromResult<IPiRpcProcess>(process);
            },
            binaryExists: _ => true);
        var repo = Tmp.CreateDir("repo");
        var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repo, extraRuntimeFactories: [factory], sharedConfig: config,
            configure: c => {
                c.InstanceId            = "instance-now";
                c.ResumeReadinessWindow = TimeSpan.FromSeconds(3);
            });
        await using var _ = orch;
        orch.ResumeLedger!.Write(Entry(repo));

        orch.LoadResumeLedger();
        await orch.ResumeOnBootAsync(CancellationToken.None);
        await WaitHarness.PollUntilAsync(() => !prompts.IsEmpty);

        List<AcpEventEnvelope> sent;
        lock (server.AcpCallOrder) sent = [.. server.AcpEventsCalls.SelectMany(c => c.Envelopes)];
        await Assert.That(server.AcpEventsCalls[0].Envelopes).IsEmpty();
        await Assert.That(sent.Select(e => e.Seq).Min()).IsEqualTo(HighWater + 1);
        await Assert.That(sent[0].Kind).IsEqualTo(AcpEventKind.SystemNote);
        await Assert.That(sent.Any(e => e.Kind == AcpEventKind.SessionStarted)).IsFalse();

        var (prompt, afterARecordedEvent) = prompts.Single();
        await Assert.That(afterARecordedEvent).IsTrue();
        await Assert.That(prompt).Contains("This session was interrupted by a kcap daemon restart");
        var i = launched!.ArgumentList.IndexOf("--session");
        await Assert.That(launched.ArgumentList[i + 1]).IsEqualTo(PiRpcRuntimeFakes.PiSessionId);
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
            ResumeLedgerEntry.CurrentSchemaVersion, AgentId, "daemon-1", stamp, stamp, "pi", "pty",
            "session-1", PiRpcRuntimeFakes.PiSessionId, launch, ResumeState.Resuming, Attempts: 0, LastError: null,
            PredecessorInstanceId: "instance-old", ResumingAt: stamp, DaemonInstanceId: null);
    }
}
