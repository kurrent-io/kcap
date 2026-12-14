using System.Collections.Concurrent;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Harness.Cursor;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.Handoff;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Resume;
using Capacitor.Cli.Core.SharedWorkspaces;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Daemon.Harness.Antigravity;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Services.ContextLog;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>
/// A booting daemon reads its predecessor's resume ledger, decides which entries to bring back, and
/// relaunches each one under its own agent id with the vendor session and a nudge prompt.
/// </summary>
public class AgentOrchestratorResumeOnBootTests {
    [TempDir] public required TempDir Tmp { get; init; }

    sealed class ResumableFactory : IHostedAgentRuntimeFactory {
        int _inFlight;
        int _maxInFlight;

        public string CliPath => "unused";
        public string Vendor { get; init; } = "cursor";
        public bool SupportsUnattended => false;
        public bool IsAvailable() => true;
        public bool ThrowsFromSupports { get; init; }
        public bool SupportsRestartResume(string? runtimeTransport) =>
            ThrowsFromSupports ? throw new InvalidOperationException("the factory faulted") : true;
        public bool ResumesIdle { get; init; }
        public bool ResumesIdleWithoutPrompt(string? runtimeTransport) => ResumesIdle;
        public volatile bool LostWork;
        public bool RuntimeLostWork { get; init; }
        int _lostWorkScans;
        public int LostWorkScans => Volatile.Read(ref _lostWorkScans);

        public bool ReportsLostWork(string? transcriptPath) {
            Interlocked.Increment(ref _lostWorkScans);

            return LostWork;
        }

        public ConcurrentQueue<RuntimeStartContext> Contexts { get; } = new();
        public TaskCompletionSource? Gate { get; set; }

        /// <summary>How many starts pass before the <see cref="Gate"/> holds the rest.</summary>
        public int UngatedStarts { get; init; }
        public bool ExitBeforeHandshake { get; init; }
        public bool PtyStyle { get; init; }
        public bool Unkillable { get; init; }
        public bool ExitsOnDispose { get; init; }
        public string? ResumeToken { get; init; }
        public bool ReopensSession { get; init; }
        public IReadOnlyList<string> ContextClaims { get; init; } = [];
        public IReadOnlyList<string> ContextCapabilities(string? cliVersion) => ContextClaims;

        /// <summary>The start finishes once the gate opens even if the attempt was cancelled meanwhile, as a vendor
        /// handshake that ignores cancellation does.</summary>
        public bool IgnoresCancellation { get; init; }
        public FakeAcpRuntime? LastAcpRuntime { get; private set; }
        public ConcurrentQueue<string> Released { get; } = new();
        public void ReleaseResumeState(string agentId) => Released.Enqueue(agentId);
        public int? ExitImmediatelyWith { get; init; }
        public int InFlight => Volatile.Read(ref _inFlight);
        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        public async Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) {
            Contexts.Enqueue(ctx);
            var now = Interlocked.Increment(ref _inFlight);
            InterlockedMax(ref _maxInFlight, now);

            try {
                if (ctx.ContextServer is { } contextServer) ContextServerConfigFiles.WriteClaude(contextServer, "kcap");
                if (Gate is { } gate && Contexts.Count > UngatedStarts) await (IgnoresCancellation ? gate.Task : gate.Task.WaitAsync(ct));
                if (ExitBeforeHandshake) throw new InvalidOperationException("the agent exited before its handshake");

                if (ExitImmediatelyWith is { } code) {
                    var exited = new FakeHostedAgentRuntime(Vendor, emitsTerminalOutput: true) { ExitCode = code };
                    exited.ExitGate.SetResult();

                    return new HostedRuntimeStart(exited, McpConfigPath: null, Transcript: null);
                }

                if (PtyStyle)
                    return new HostedRuntimeStart(new FakeHostedAgentRuntime(Vendor, emitsTerminalOutput: true) {
                        IgnoresTerminate = Unkillable, ExitsOnDispose = ExitsOnDispose, LostWorkAtResume = RuntimeLostWork,
                        // A pid no real process can have, so cleanup's own liveness check never reaches one.
                        Pid = Unkillable ? int.MaxValue : 0, StartIdentity = Unkillable ? "test-identity" : null,
                    },
                        McpConfigPath: null, Transcript: null);

                var runtime = ReopensSession && ctx.ResumeSessionId is { } reopened
                    ? new FakeAcpRuntime { Vendor = Vendor, Cwd = ctx.Worktree.Path, AcpSessionId = reopened, Reopened = true, NeverExits = Unkillable,
                        Pid = Unkillable ? int.MaxValue : 0, StartIdentity = Unkillable ? "test-identity" : null }
                    : new FakeAcpRuntime { Vendor = Vendor, Cwd = ctx.Worktree.Path, VendorResumeToken = ResumeToken };
                LastAcpRuntime = runtime;

                return new HostedRuntimeStart(runtime, McpConfigPath: null, Transcript: runtime);
            } finally {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        static void InterlockedMax(ref int target, int value) {
            int seen;
            while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
        }
    }

    /// <summary>A daemon store the test owns, for what a stop leaves behind: the harness deletes its own on dispose.</summary>
    [TempDaemonPaths] public required TempDaemonStore OwnStore { get; init; }

    sealed record Fixture(AgentOrchestrator Orch, CaptureServerConnection Server, ResumableFactory Factory, DaemonConfig Config, string Repo);

    Fixture Build(ResumableFactory? factory = null, Action<DaemonConfig>? configure = null, TimeProvider? time = null,
                  CaptureServerConnection? server = null, Func<DaemonConfig, DaemonRecorder>? recorder = null) {
        var repo   = Tmp.CreateDir("repo");
        server ??= new CaptureServerConnection();
        factory ??= new ResumableFactory();
        DaemonConfig? captured = null;
        var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repo, extraRuntimeFactories: [factory],
            configure: c => {
                captured = c;
                c.InstanceId = "instance-now";
                c.ResumeReadinessWindow = TimeSpan.FromMilliseconds(100);
                configure?.Invoke(c);
            },
            timeProvider: time, recorder: recorder);

        return new Fixture(orch, server, factory, captured!, repo);
    }

    ResumeLedgerEntry Entry(
            Fixture f, string agentId, string? worktree = null, string? vendorSession = "vendor-session-1",
            bool isPrivate = false, ResumeState state = ResumeState.Resuming, DateTimeOffset? at = null,
            string? predecessor = "instance-old", string? daemonInstanceId = null, bool standalone = false,
            string vendor = "cursor", string? permissionMode = null, string title = "the thing", bool? titleDerived = null,
            IReadOnlyList<string>? inherited = null, bool? awaitingInput = null, WorkLocation work = WorkLocation.OwnedWorktree,
            string? store = null, string[]? contextTools = null, string? posture = null) {
        var stamp = at ?? TimeProvider.System.GetUtcNow();
        var path  = worktree ?? Tmp.CreateDir($"wt-{agentId}");
        // An in-place entry records its directory as both, as the launch does.
        var launch = new ResumeLaunchDescriptor(
            Prompt: "build the thing", Model: "auto", Effort: null, RepoPath: work == WorkLocation.InPlace ? path : f.Repo,
            WorktreePath: path, Work: work,
            GitRelativeCwd: null, SandboxPolicy: null, ApprovalPolicy: null, PermissionPreset: null,
            McpConfigPath: null, Title: title, IsPrivate: isPrivate, Origin: "server",
            RequesterUserId: "user-1", RequesterDisplay: "User One", ConsentSource: "default",
            ConsentAt: stamp.ToString("O"), FlowRunId: null, FlowRole: null,
            WorktreeBranch: $"capacitor/custom-{agentId}", WorktreeIsStandalone: standalone, WorktreeSourceRepo: f.Repo,
            PermissionMode: permissionMode, TitleDerived: titleDerived,
            // An in-place entry records the store it was resumed under, as the launch does.
            AccountDirectory: store ?? (work == WorkLocation.InPlace ? CursorStore(f) : null), ContextTools: contextTools,
            Posture: posture);
        var entry = new ResumeLedgerEntry(
            ResumeLedgerEntry.CurrentSchemaVersion, agentId, "daemon-1", stamp, stamp, vendor, "acp",
            $"session-{agentId}", vendorSession, launch, state, Attempts: 0, LastError: null,
            PredecessorInstanceId: predecessor, ResumingAt: state == ResumeState.Resuming ? stamp : null,
            DaemonInstanceId: daemonInstanceId, InheritedAgentIds: inherited, AwaitingInput: awaitingInput);
        f.Orch.ResumeLedger!.Write(entry);

        return entry;
    }

    /// <summary>Every entry records a posture, a solo agent's included, so a resumed agent is a group participant only
    /// for what a group launch alone carries: its context tools (or a shared workspace). A solo agent read as grouped
    /// would be failed once the server refused its transcript.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_resumed_agent_is_a_group_participant_only_when_its_launch_was(bool grouped) {
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "posture-1", posture: Capacitor.Cli.Core.GroupChats.AgentPostures.Write,
            contextTools: grouped ? [ContextServerWire.ReadLog] : null);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Orch.GetAgentForTest("posture-1")!.InGroup).IsEqualTo(grouped);
    }

    /// <summary>A server restart can drop the connection under a resume, whose registration then fails "connection is not
    /// active". The resume waits for the server and runs again, rather than leaving the agent interrupted.</summary>
    [Test]
    public async Task A_resume_the_connection_drops_under_waits_for_the_server_and_runs_again() {
        var entered = new TaskCompletionSource();
        var gate    = new TaskCompletionSource();
        var server  = new CaptureServerConnection { AgentRegisteredFailTimes = 1, AgentRegisteredEntered = entered, AgentRegisteredGate = gate };
        var f = Build(server: server);
        await using var _ = f.Orch;
        f.Orch.ResumeConnectionPoll = TimeSpan.FromMilliseconds(20);
        Entry(f, "outage-1");

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        server.Ready = false;
        gate.SetResult();
        await Task.Delay(200);
        server.Ready = true;
        await lane.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(f.Orch.GetAgentForTest("outage-1")).IsNotNull();
        await Assert.That(server.AgentRegisteredCallCount).IsEqualTo(2);
        await Assert.That(f.Orch.ResumeLedger!.TryRead("outage-1")!.State).IsNotEqualTo(ResumeState.Interrupted);
    }

    /// <summary>During an outage the session's lease reads as unreachable, which leaves the agent interrupted once the
    /// hand-off window passes; the resume starts only once the server is back.</summary>
    [Test]
    public async Task A_resume_starts_once_the_server_is_back() {
        var server = new CaptureServerConnection { Ready = false };
        server.BeginResume = _ => server.Ready ? new HandoffTakeoverAdmission("lease-1", null, 60) : null;
        var f = Build(server: server);
        await using var _ = f.Orch;
        f.Orch.ResumeConnectionPoll = TimeSpan.FromMilliseconds(20);
        f.Orch.HandoffSuccessorWindow = TimeSpan.FromMilliseconds(100);
        Entry(f, "outage-3");

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await Task.Delay(400);
        server.Ready = true;
        await lane.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(f.Orch.GetAgentForTest("outage-3")).IsNotNull();
    }

    /// <summary>Holds a resume's registration in its wait for the server: the first send throws while the connection is
    /// down, and it stays down.</summary>
    async Task<(Fixture F, CaptureServerConnection Server, Task Lane)> RegistrationWaitingAsync(string id) {
        var entered = new TaskCompletionSource();
        var gate    = new TaskCompletionSource();
        var server  = new CaptureServerConnection { AgentRegisteredFailTimes = 1, AgentRegisteredEntered = entered, AgentRegisteredGate = gate };
        var f = Build(server: server, configure: c => c.Store = OwnStore.Store);
        f.Orch.ResumeConnectionPoll = TimeSpan.FromMilliseconds(20);
        Entry(f, id);

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        server.Ready = false;
        gate.SetResult();
        await Task.Delay(100);

        return (f, server, lane);
    }

    /// <summary>A daemon stop while a resume's registration waits for the server is no failed launch: nothing is reported,
    /// and the entry stays for the next boot to resume.</summary>
    [Test]
    public async Task A_daemon_stop_during_the_registration_wait_leaves_the_agent_for_the_next_boot() {
        var (f, server, lane) = await RegistrationWaitingAsync("stop-wait-1");
        var ledger = ResumeLedgerStore.For(OwnStore.Store, f.Config.Name);

        await f.Orch.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        await lane.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(server.LaunchFailedCalls).IsEmpty();
        // Boot resumes any entry not interrupted; this one was published, so it reads running.
        var entry = ledger.TryRead("stop-wait-1");
        await Assert.That(entry).IsNotNull();
        await Assert.That(entry!.State).IsNotEqualTo(ResumeState.Interrupted);
    }

    /// <summary>A daemon stop before the resume starts, while it waits for the server, leaves the entry as it was.</summary>
    [Test]
    public async Task A_daemon_stop_during_the_wait_before_a_resume_leaves_the_agent_for_the_next_boot() {
        var server = new CaptureServerConnection { Ready = false };
        var f = Build(server: server, configure: c => c.Store = OwnStore.Store);
        f.Orch.ResumeConnectionPoll = TimeSpan.FromMilliseconds(20);
        Entry(f, "stop-wait-2");

        f.Orch.LoadResumeLedger();
        var ledger = ResumeLedgerStore.For(OwnStore.Store, f.Config.Name);
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await Task.Delay(100);
        await f.Orch.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        await lane.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(server.AgentRegisteredCallCount).IsEqualTo(0);
        await Assert.That(server.LaunchFailedCalls).IsEmpty();
        await Assert.That(ledger.TryRead("stop-wait-2")?.State).IsEqualTo(ResumeState.Resuming);
    }

    /// <summary>A stop of the agent while its resume waits for the server ends it as a stop: the wait ends with it, no
    /// failed launch is reported and nothing registers it afterwards.</summary>
    [Test]
    public async Task A_stop_during_the_registration_wait_ends_the_agent_as_a_stop() {
        var (f, server, lane) = await RegistrationWaitingAsync("stop-wait-3");
        await using var _ = f.Orch;

        await f.Orch.SubmitServerStopAgentForTest("stop-wait-3");
        await lane.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(server.LaunchFailedCalls).IsEmpty();
        await Assert.That(server.AgentRegisteredCallCount).IsEqualTo(1);
        await Assert.That(f.Orch.ResumeLedger!.TryRead("stop-wait-3")?.State).IsNotEqualTo(ResumeState.Interrupted);
    }

    /// <summary>Only a stop makes a cancelled resume launch no failure: a registration cancelled by anything else, here an
    /// invocation the transport keeps cancelling past the wait, is reported as a failed launch.</summary>
    [Test]
    public async Task A_resume_cancelled_by_something_other_than_a_stop_reports_the_failed_launch() {
        var server = new CaptureServerConnection {
            AgentRegisteredFailTimes = int.MaxValue, AgentRegisteredFailure = () => new OperationCanceledException("invocation cancelled"),
        };
        var f = Build(server: server);
        await using var _ = f.Orch;
        f.Orch.ResumeConnectionPoll = TimeSpan.FromMilliseconds(20);
        f.Orch.ResumeConnectionWait = TimeSpan.FromMilliseconds(200);
        Entry(f, "cancelled-1");

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(server.LaunchFailedCalls.Select(c => c.AgentId)).Contains("cancelled-1");
    }

    /// <summary>A server that stays away is waited for only so long: the resume then runs, and fails or not as it would
    /// have without the wait.</summary>
    [Test]
    public async Task A_resume_waits_for_the_server_only_so_long() {
        var server = new CaptureServerConnection { Ready = false };
        var f = Build(server: server);
        await using var _ = f.Orch;
        f.Orch.ResumeConnectionPoll = TimeSpan.FromMilliseconds(20);
        f.Orch.ResumeConnectionWait = TimeSpan.FromMilliseconds(300);
        Entry(f, "outage-2");

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(server.AgentRegisteredCallCount).IsEqualTo(1);
    }

    /// <summary>The resumed runtime is handed the turn the keep stop cut. The entry keeps it until the server has accepted
    /// the resumed session's first event, which carries the marker: a stop or crash before that would otherwise lose the
    /// marker and the record of the cut together.</summary>
    [Test]
    public async Task A_resume_keeps_the_cut_turn_until_the_server_accepts_the_marker() {
        var server = new CaptureServerConnection {
            AcpEventsAckOverride = batch => batch.Length == 0 ? new AcpBatchAck(41, 41) : new AcpBatchAck(batch[^1].Seq, batch[^1].Seq)
        };
        var f = Build(new ResumableFactory { ReopensSession = true }, c => c.ResumeReadinessWindow = TimeSpan.FromSeconds(3), server: server);
        await using var _ = f.Orch;
        var entry = Entry(f, "cut-resume-1");
        f.Orch.ResumeLedger!.Write(entry with { CutTurnId = "turn-7" });

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await WaitHarness.PollUntilAsync(() => f.Orch.GetAgentForTest("cut-resume-1")?.AcpForwarder is not null);

        await Assert.That(f.Factory.Contexts.Single().CutTurnId).IsEqualTo("turn-7");
        await Assert.That(f.Orch.ResumeLedger!.TryRead("cut-resume-1")!.CutTurnId).IsEqualTo("turn-7");

        f.Factory.LastAcpRuntime!.EnvelopesWriter.TryWrite(new AcpEventEnvelope { Kind = AcpEventKind.UserMessage, Text = "[Request interrupted by user]" });
        await WaitHarness.WaitBoundedAsync(lane, "the resume lane");
        await WaitHarness.PollUntilAsync(() => f.Orch.ResumeLedger!.TryRead("cut-resume-1")!.CutTurnId is null);
    }

    sealed class BrokenClock : TimeProvider {
        public override long GetTimestamp() => throw new InvalidOperationException("The recorder's restore failed.");
    }

    /// <summary>What a restore can't get through costs some transcript. The agents behind it are still owed their resume.</summary>
    [Test]
    public async Task A_failed_recording_restore_still_resumes_the_agents() {
        var f = Build(
            new ResumableFactory { PtyStyle = true },
            configure: c => c.RecordHostedClaude = true,
            recorder: c => {
                var probe = new RecordingProbe();
                probe.Report(true);

                return new DaemonRecorder(
                    c, new CapacitorServer(c.ServerUrl, c.ConfigRoot, Resolutions.None(c.ConfigRoot)), probe, () => new FakeRecorderTransport(),
                    (_, _, _, _) => new FakeRecorderHousekeeping(), new BrokenClock(), NullLogger<DaemonRecorder>.Instance);
            });
        await using var _ = f.Orch;
        new RecordedSourceList(f.Config.Store.StateDirectory(f.Config.Name), NullLogger.Instance)
            .TryAdd(new RecordedSource("gone", "fedcba9876543210fedcba9876543210", null, Tmp.PathTo("left.jsonl"), "claude", null, false));
        Entry(f, "resume-behind");

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Factory.Contexts.Count).IsEqualTo(1);
    }

    /// <summary>An agent that was waiting comes back waiting, with nothing sent, but only where the runtime can resume
    /// without a turn. Mid-turn, an entry from an older daemon that recorded no wait, or a runtime that needs a first turn
    /// all get the nudge.</summary>
    [Test]
    [Arguments(true, true, false)]
    [Arguments(true, false, true)]
    [Arguments(true, null, true)]
    [Arguments(false, true, true)]
    public async Task Only_a_waiting_agent_on_a_runtime_that_resumes_without_a_turn_comes_back_without_the_nudge(
            bool resumesIdle, bool? awaitingInput, bool nudged) {
        var f = Build(new ResumableFactory { PtyStyle = true, ResumesIdle = resumesIdle });
        await using var _ = f.Orch;
        var entry = Entry(f, "resume-idle", awaitingInput: awaitingInput);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var ctx = f.Factory.Contexts.Single();
        await Assert.That(ctx.Prompt).IsEqualTo(nudged ? ResumeNudge.Build(entry.ResumingAt!.Value, "build the thing") : "");
        await Assert.That(f.Orch.GetAgentForTest("resume-idle")!.ActivityClock.AwaitingInput).IsEqualTo(!nudged);
        // The running entry records the resumed agent's own state, which a kill before the next stop leaves behind.
        await Assert.That(f.Orch.ResumeLedger!.TryRead("resume-idle")!.AwaitingInput).IsEqualTo(!nudged);
    }

    /// <summary>A killed daemon writes nothing at its stop, so a waiting state the entry took from the agent's last
    /// edge is all that tells its successor the agent was idle.</summary>
    [Test]
    public async Task A_killed_daemons_idle_agent_comes_back_without_the_nudge() {
        var f = Build(new ResumableFactory { PtyStyle = true, ResumesIdle = true });
        await using var _ = f.Orch;
        Entry(f, "killed-idle", state: ResumeState.Running, predecessor: null, daemonInstanceId: "instance-killed", awaitingInput: true);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Factory.Contexts.Single().Prompt).IsEqualTo("");
        await Assert.That(f.Orch.GetAgentForTest("killed-idle")!.ActivityClock.AwaitingInput).IsTrue();
    }

    /// <summary>A resume's prompt is the daemon's own nudge, and the dispatch the first launch's prompt carried was that
    /// prompt's, so the relaunch names none</summary>
    [Test]
    public async Task A_resume_carries_no_launch_dispatch() {
        var f = Build(new ResumableFactory { PtyStyle = true });
        await using var _ = f.Orch;
        Entry(f, "killed-busy", state: ResumeState.Running, predecessor: null, daemonInstanceId: "instance-killed");

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Factory.Contexts.Single().LaunchDispatchId).IsNull();
    }

    /// <summary>A killed daemon last wrote the entry at launch, so its heartbeat is the nearer time the agent was
    /// last alive, and the time the nudge has to name.</summary>
    [Test]
    public async Task The_nudge_names_the_predecessors_last_heartbeat_over_an_older_entry() {
        var f = Build(new ResumableFactory { PtyStyle = true });
        await using var _ = f.Orch;
        var launchedAt = DateTimeOffset.FromUnixTimeSeconds(TimeProvider.System.GetUtcNow().ToUnixTimeSeconds() - 3 * 3600);
        var beat       = launchedAt + TimeSpan.FromHours(2);
        Entry(f, "killed-busy", state: ResumeState.Running, at: launchedAt, predecessor: null, daemonInstanceId: "instance-killed");
        f.Config.Store.EnsureDirectory();
        var heartbeat = f.Config.Store.HeartbeatPath(f.Config.Name);
        await File.WriteAllBytesAsync(heartbeat, []);
        File.SetLastWriteTimeUtc(heartbeat, beat.UtcDateTime);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Factory.Contexts.Single().Prompt).IsEqualTo(ResumeNudge.Build(beat, "build the thing"));
    }

    /// <summary>A restart resume holds the session's lease from before it re-registers until the readiness window
    /// passes, so a hand-off cannot take the session over from under it; a server without the lease resumes as before.</summary>
    [Test]
    public async Task A_restart_resume_holds_the_sessions_lease_until_readiness() {
        var server = new CaptureServerConnection { BeginResume = _ => new HandoffTakeoverAdmission("lease-1", null, 60) };
        var f = Build(new ResumableFactory { PtyStyle = true }, server: server);
        await using var _ = f.Orch;
        Entry(f, "leased-1");

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(server.ResumeBegins.ToArray()).IsEquivalentTo(["session-leased-1"]);
        await Assert.That(server.HandoffEnds.ToArray()).IsEquivalentTo(["lease-1"]);
        await Assert.That(f.Orch.ResumeLedger!.TryRead("leased-1")!.State).IsEqualTo(ResumeState.Running);
    }

    /// <summary>The server relaunches a stopped agent's session as soon as it hears of the stop, and refuses that relaunch
    /// while the restart resume's lease is held: a stop inside the readiness window ends the lease first.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_stop_inside_a_restart_resumes_readiness_window_ends_the_lease_before_the_stop_is_reported(bool keep) {
        var order  = new ConcurrentQueue<string>();
        var server = new CaptureServerConnection {
            BeginResume         = _ => new HandoffTakeoverAdmission("lease-1", null, 60),
            OnAgentUnregistered = () => order.Enqueue("unregistered"),
        };
        server.EndHandoff = _ => { order.Enqueue("lease ended"); return Task.CompletedTask; };
        var f = Build(new ResumableFactory { PtyStyle = true }, c => c.ResumeReadinessWindow = TimeSpan.FromMinutes(2), server: server);
        await using var _ = f.Orch;
        Entry(f, "leased-1");

        f.Orch.LoadResumeLedger();
        var resuming = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await WaitHarness.PollUntilAsync(() => f.Orch.GetAgentForTest("leased-1") is not null);
        if (keep) await f.Orch.HandleStopAgentKeepingSessionForTest(new StopAgentKeepingSessionCommand("leased-1"));
        else await f.Orch.SubmitServerStopAgentForTest("leased-1");
        await WaitHarness.PollUntilAsync(() => order.Contains("unregistered"));
        await resuming.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(order.ToArray()).IsEquivalentTo(["lease ended", "unregistered"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    /// <summary>A private agent's session is unknown to the server, so its restart resume takes no lease and resumes.</summary>
    [Test]
    public async Task A_private_restart_resume_takes_no_lease() {
        var server = new CaptureServerConnection { BeginResume = _ => new HandoffTakeoverAdmission(null, "source_unavailable", 0) };
        var f = Build(new ResumableFactory { PtyStyle = true }, server: server);
        await using var _ = f.Orch;
        Entry(f, "private-1", isPrivate: true);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(server.ResumeBegins).IsEmpty();
        await Assert.That(f.Orch.ResumeLedger!.TryRead("private-1")!.State).IsEqualTo(ResumeState.Running);
    }

    /// <summary>A session a hand-off holds is being taken over: neither resumed nor continued, which would take it over
    /// a second time.</summary>
    [Test]
    public async Task A_reserved_session_is_interrupted_without_a_resume_or_a_continuation() {
        var server = new CaptureServerConnection { BeginResume = _ => new HandoffTakeoverAdmission(null, "source_reserved", 0) };
        var f = Build(new ResumableFactory { PtyStyle = true }, server: server);
        await using var _ = f.Orch;
        Entry(f, "reserved-1");
        var continued = 0;
        f.Orch.ContinueEntry = (_, _, _) => {
            Interlocked.Increment(ref continued);
            return Task.FromResult(ResumeOutcome.Interrupted);
        };

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Factory.Contexts).IsEmpty();
        await Assert.That(continued).IsEqualTo(0);
        var after = f.Orch.ResumeLedger!.TryRead("reserved-1")!;
        await Assert.That((after.State, after.LastError)).IsEqualTo((ResumeState.Interrupted, "source_reserved"));
    }

    /// <summary>Any refusal leaves the session unfenced, not only a reservation: neither resumed nor continued.</summary>
    [Test]
    public async Task A_refused_lease_is_interrupted_without_a_resume_or_a_continuation() {
        var server = new CaptureServerConnection { BeginResume = _ => new HandoffTakeoverAdmission(null, "source_unavailable", 0) };
        var f = Build(new ResumableFactory { PtyStyle = true }, server: server);
        await using var _ = f.Orch;
        Entry(f, "refused-1");
        var continued = 0;
        f.Orch.ContinueEntry = (_, _, _) => {
            Interlocked.Increment(ref continued);
            return Task.FromResult(ResumeOutcome.Interrupted);
        };

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Factory.Contexts).IsEmpty();
        await Assert.That(continued).IsEqualTo(0);
        var after = f.Orch.ResumeLedger!.TryRead("refused-1")!;
        await Assert.That((after.State, after.LastError)).IsEqualTo((ResumeState.Interrupted, "source_lease_refused: source_unavailable"));
    }

    /// <summary>A lease lost before the readiness window passes may have let a hand-off in: the resumed agent is
    /// ended and the entry interrupted, not continued.</summary>
    [Test]
    public async Task A_lease_lost_during_readiness_ends_the_resume_without_a_continuation() {
        var server = new CaptureServerConnection {
            BeginResume  = _ => new HandoffTakeoverAdmission("lease-1", null, 60),
            RenewHandoff = (_, _) => Task.FromResult(false),
        };
        var f = Build(new ResumableFactory { PtyStyle = true }, c => c.ResumeReadinessWindow = TimeSpan.FromSeconds(2), server: server);
        await using var _ = f.Orch;
        f.Orch.SourceLeaseRenewal = TimeSpan.FromMilliseconds(50);
        Entry(f, "lost-1");
        var continued = 0;
        f.Orch.ContinueEntry = (_, _, _) => {
            Interlocked.Increment(ref continued);
            return Task.FromResult(ResumeOutcome.Interrupted);
        };

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(continued).IsEqualTo(0);
        var after = f.Orch.ResumeLedger!.TryRead("lost-1")!;
        await Assert.That((after.State, after.LastError)).IsEqualTo((ResumeState.Interrupted, "source_lease_lost"));
    }

    /// <summary>A lease lost while a runtime that will not die resumes is not settled as failed: the live agent stays the
    /// session's, rather than being reported gone beside a hand-off.</summary>
    [Test]
    public async Task A_lost_lease_on_a_runtime_that_will_not_stop_keeps_it_running() {
        var server = new CaptureServerConnection {
            BeginResume  = _ => new HandoffTakeoverAdmission("lease-1", null, 60),
            RenewHandoff = (_, _) => Task.FromResult(false),
        };
        var f = Build(new ResumableFactory { PtyStyle = true, Unkillable = true }, c => c.ResumeReadinessWindow = TimeSpan.FromSeconds(1), server: server);
        await using var _ = f.Orch;
        f.Orch.SourceLeaseRenewal = TimeSpan.FromMilliseconds(50);
        Entry(f, "stuck-1");

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Orch.ResumeLedger!.TryRead("stuck-1")!.State).IsEqualTo(ResumeState.Running);
    }

    /// <summary>A runtime that will not die is never continued beside, whether its lease lapsed or the server refused
    /// its transcript: it stays the session's resumed agent.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_refused_transcript_on_a_runtime_that_will_not_stop_is_not_continued(bool leaseLost) {
        using var silence = new CancellationTokenSource();
        var server = new CaptureServerConnection {
            BeginResume         = _ => new HandoffTakeoverAdmission("lease-1", null, 60),
            RenewHandoff        = (_, _) => Task.FromResult(!leaseLost),
            AcpEventsAckOverride = _ => new AcpBatchAck(41, 41),
            AcpEventsBlockUntil = silence,
        };
        var f = Build(new ResumableFactory { ReopensSession = true, Unkillable = true },
            c => c.ResumeReadinessWindow = TimeSpan.FromMilliseconds(500), server: server);
        await using var _ = f.Orch;
        f.Orch.ProcessStillOurs = (_, _) => true;
        f.Orch.SourceLeaseRenewal = TimeSpan.FromMilliseconds(50);
        Entry(f, "stuck-acp-1");
        var continued = 0;
        f.Orch.ContinueEntry = (_, _, _) => {
            Interlocked.Increment(ref continued);
            return Task.FromResult(ResumeOutcome.Interrupted);
        };

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await silence.CancelAsync();

        await Assert.That(continued).IsEqualTo(0);
        await Assert.That(f.Factory.LastAcpRuntime!.HasExited).IsFalse();
    }

    /// <summary>An in-place entry is authorized again before its restart resume: a directory replaced by a link to
    /// somewhere else, or no longer allowed, while the daemon was down is neither resumed nor continued, and an intact one
    /// resumes.</summary>
    [Test]
    [Arguments("replaced")]
    [Arguments("disallowed")]
    [Arguments("intact")]
    public async Task An_in_place_directory_is_authorized_again_before_its_restart_resume(string change) {
        Skip.When(OperatingSystem.IsWindows() && change == "replaced", "symlinks need a privilege on Windows");
        // Allowed as resolved, the form the entry records: a Mac's temp root is a symlink into /private.
        var allowed = ResolvedDirectory("own");
        var f = Build(new ResumableFactory { PtyStyle = true }, c => c.AllowedRepoPaths = [.. c.AllowedRepoPaths, allowed]);
        await using var _ = f.Orch;
        var own = change == "disallowed" ? ResolvedDirectory("outside") : allowed;
        Entry(f, "in-place-1", worktree: own, work: WorkLocation.InPlace);
        if (change == "replaced") {
            Directory.Delete(own);
            Directory.CreateSymbolicLink(own, Tmp.CreateDir("elsewhere"));
        }
        var replaced = change != "intact";
        var continued = 0;
        f.Orch.ContinueEntry = (_, _, _) => {
            Interlocked.Increment(ref continued);
            return Task.FromResult(ResumeOutcome.Interrupted);
        };

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var after = f.Orch.ResumeLedger!.TryRead("in-place-1")!;
        await Assert.That(continued).IsEqualTo(0);
        if (replaced) {
            await Assert.That(f.Factory.Contexts).IsEmpty();
            await Assert.That((after.State, after.LastError)).IsEqualTo((ResumeState.Interrupted, "resume_directory_not_allowed"));
        } else {
            await Assert.That(after.State).IsEqualTo(ResumeState.Running);
        }
    }

    /// <summary>A guest of a shared workspace resumes in the held tree as a guest: the tree is not its own, so it
    /// carries no branch, and the sweep keeps it for the ledger.</summary>
    [Test]
    public async Task A_restart_resumes_a_shared_guest_in_place() {
        var f = Build(new ResumableFactory { PtyStyle = true });
        await using var _ = f.Orch;
        var held = Tmp.CreateDir("held-tree");
        Entry(f, "guest-1", worktree: held, work: WorkLocation.Shared);
        f.Orch.SharedWorkspaceHolds.Adopt("g1", held, "host-1");
        f.Orch.SharedWorkspaceHolds.AddHolder("g1", "guest-1");

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var ctx = f.Factory.Contexts.Single();
        await Assert.That(ctx.Work).IsEqualTo(WorkLocation.Shared);
        await Assert.That(ctx.Worktree.Path).IsEqualTo(CanonicalPath.Resolve(held));
        await Assert.That(ctx.Worktree.OwnsBranch).IsFalse();
        await Assert.That(f.Orch.LedgerWorktreePaths()).Contains(held);
    }

    /// <summary>A host adopted from its ledger entry stops holding the tree once that entry is discarded, so the
    /// workspace's release can finish.</summary>
    [Test]
    public async Task A_discarded_ledgered_host_stops_holding_its_workspace() {
        var f = Build(new ResumableFactory { PtyStyle = true });
        await using var _ = f.Orch;
        using var repo = GitRepo.CreateWithCommit("ledgered-host");
        var tree = Tmp.PathTo("host-tree");
        repo.Do("worktree", "add", "-q", "--detach", tree);
        Entry(f, "host-1", worktree: tree, state: ResumeState.Interrupted);
        var adopted = await f.Orch.SharedWorkspaces.AdoptAsync(new("g1", "host-1", "c1"));

        f.Orch.TryDiscardResumeEntry("host-1");
        await WaitHarness.PollUntilAsync(() => f.Orch.SharedWorkspaceHolds.Find("g1")!.Agents.Length == 0);
        var release = await f.Orch.SharedWorkspaces.ReleaseAsync(new("g1", "c2"));

        await Assert.That(adopted.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Held);
        await Assert.That(release.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Released);
        await Assert.That(Directory.Exists(tree)).IsFalse();
    }

    /// <summary>An in-place entry that goes straight to a continuation, having no session to resume natively, is still
    /// authorized: a directory no longer allowed starts nothing.</summary>
    [Test]
    public async Task An_in_place_continuation_in_a_directory_no_longer_allowed_starts_nothing() {
        var f = Build(new ResumableFactory { PtyStyle = true });
        await using var _ = f.Orch;
        Entry(f, "in-place-cont-1", worktree: ResolvedDirectory("outside-cont"), vendorSession: null, work: WorkLocation.InPlace);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Factory.Contexts).IsEmpty();
        await Assert.That(f.Orch.ResumeLedger!.TryRead("in-place-cont-1")!.State).IsEqualTo(ResumeState.Interrupted);
    }

    static string CursorStore(Fixture f) =>
        AccountDirectory.Normalize(Directory.CreateDirectory(f.Orch.HarnessesForTest.Of<CursorHarness>().Paths.CursorDir).FullName);

    /// <summary>An in-place entry is resumed after a restart only under the store it recorded: one that no longer matches
    /// is neither resumed nor continued, since a continuation would use the same store.</summary>
    [Test]
    public async Task An_in_place_restart_resume_under_a_changed_store_starts_nothing() {
        var allowed = ResolvedDirectory("own-store");
        var f = Build(new ResumableFactory { PtyStyle = true }, c => c.AllowedRepoPaths = [.. c.AllowedRepoPaths, allowed]);
        await using var _ = f.Orch;
        Entry(f, "in-place-store-1", worktree: allowed, work: WorkLocation.InPlace, store: AccountDirectory.Normalize(Tmp.CreateDir("other-store")));
        var continued = 0;
        f.Orch.ContinueEntry = (_, _, _) => {
            Interlocked.Increment(ref continued);
            return Task.FromResult(ResumeOutcome.Interrupted);
        };

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Factory.Contexts).IsEmpty();
        await Assert.That(continued).IsEqualTo(0);
        await Assert.That(f.Orch.ResumeLedger!.TryRead("in-place-store-1")!.LastError).IsEqualTo(ResumeInPlaceRefusals.StoreChanged);
    }

    string ResolvedDirectory(string name) {
        Tmp.CreateDir(name);

        return Tmp.GetResolvedPath(name);
    }

    /// <summary>A lease lost while the start was still running, before any agent existed, may have let a hand-off in:
    /// the start that then fails is not continued.</summary>
    [Test]
    public async Task A_lease_lost_before_a_failed_start_is_not_continued() {
        var gate   = new TaskCompletionSource();
        var server = new CaptureServerConnection {
            BeginResume  = _ => new HandoffTakeoverAdmission("lease-1", null, 60),
            RenewHandoff = (_, _) => Task.FromResult(false),
        };
        var f = Build(new ResumableFactory { Gate = gate, ExitBeforeHandshake = true }, server: server);
        await using var _ = f.Orch;
        f.Orch.SourceLeaseRenewal = TimeSpan.FromMilliseconds(50);
        Entry(f, "early-1");
        var continued = 0;
        f.Orch.ContinueEntry = (_, _, _) => {
            Interlocked.Increment(ref continued);
            return Task.FromResult(ResumeOutcome.Interrupted);
        };

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await WaitHarness.PollUntilAsync(() => !server.HandoffRenews.IsEmpty);
        await Task.Delay(200);
        gate.SetResult();
        await WaitHarness.WaitBoundedAsync(lane, "the resume lane");

        await Assert.That(continued).IsEqualTo(0);
        await Assert.That(f.Orch.ResumeLedger!.TryRead("early-1")!.LastError).IsEqualTo("source_lease_lost");
    }

    /// <summary>A server that holds the lease call open without answering is bounded by the retry window, so the entry
    /// is interrupted rather than holding the resume lane.</summary>
    [Test]
    public async Task A_lease_call_the_server_never_answers_is_bounded_by_the_window() {
        var server = new CaptureServerConnection { BeginResumeHangs = true };
        var f = Build(new ResumableFactory { PtyStyle = true }, server: server);
        await using var _ = f.Orch;
        f.Orch.HandoffSuccessorWindow = TimeSpan.FromMilliseconds(300);
        f.Orch.HandoffSuccessorRetry  = TimeSpan.FromMilliseconds(50);
        Entry(f, "hung-1");

        f.Orch.LoadResumeLedger();
        await WaitHarness.WaitBoundedAsync(f.Orch.ResumeOnBootAsync(CancellationToken.None), "the resume lane");

        await Assert.That(f.Orch.ResumeLedger!.TryRead("hung-1")!.LastError).IsEqualTo("source_lease_unreachable");
    }

    /// <summary>A lost lease does not settle a refused survivor as gone because its disposed runtime reads exited: its
    /// process still holds the lease.</summary>
    [Test]
    public async Task A_lost_lease_does_not_override_a_refused_survivors_evidence() {
        var factory = new ResumableFactory { PtyStyle = true, Unkillable = true, ExitsOnDispose = true };
        var server  = new CaptureServerConnection {
            BeginResume  = _ => new HandoffTakeoverAdmission("lease-1", null, 60),
            RenewHandoff = (_, _) => Task.FromResult(factory.Contexts.IsEmpty),
        };
        var f = Build(factory, server: server);
        await using var _ = f.Orch;
        f.Orch.ProcessStillOurs   = (_, _) => true;
        f.Orch.SourceLeaseRenewal = TimeSpan.FromMilliseconds(50);
        f.Server.RegistrationResponse = _ => {
            Thread.Sleep(200);
            return new AgentRegisteredResponse(false, "recorded_failure");
        };
        Entry(f, "refused-lost-1");

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Orch.ResumeLedger!.TryRead("refused-lost-1")!.LastError).IsEqualTo("runtime_unstopped");
        await Assert.That(f.Server.HandoffEnds).IsEmpty();
    }

    /// <summary>A refused registration whose runtime will not die is not continued under a new id beside it.</summary>
    [Test]
    public async Task A_refused_registration_on_a_runtime_that_will_not_stop_is_not_continued() {
        var f = Build(new ResumableFactory { PtyStyle = true, Unkillable = true });
        await using var _ = f.Orch;
        f.Orch.ProcessStillOurs = (_, _) => true;
        f.Server.RegistrationResponse = _ => new AgentRegisteredResponse(false, "recorded_failure");
        Entry(f, "refused-stuck-1");
        var continued = 0;
        f.Orch.ContinueEntry = (_, _, _) => {
            Interlocked.Increment(ref continued);
            return Task.FromResult(ResumeOutcome.Interrupted);
        };

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(continued).IsEqualTo(0);
        await Assert.That(f.Orch.ResumeLedger!.TryRead("refused-stuck-1")!.LastError).IsEqualTo("runtime_unstopped");
        // Its runtime lives, and a status for the refused id would overwrite what the server recorded.
        await Assert.That(f.Server.ShutdownReports.Where(r => r.AgentId == "refused-stuck-1")).IsEmpty();
    }

    /// <summary>A clock on which the wait between two lease begins is over as it starts. On the real one a loaded
    /// host can spend the whole window on the first begin, and the retry this test counts never happens.</summary>
    sealed class RetryElapsingTime(TimeSpan retry) : FakeTimeProvider {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == retry) Advance(retry);

            return timer;
        }
    }

    /// <summary>A server that has the lease but does not answer for it leaves the session unfenced: after the retry
    /// window the entry is interrupted, neither resumed nor continued.</summary>
    [Test]
    public async Task A_lease_begin_that_never_reaches_the_server_is_interrupted_without_a_continuation() {
        var retry  = TimeSpan.FromMilliseconds(50);
        var server = new CaptureServerConnection { BeginResume = _ => throw new InvalidOperationException("connection lost") };
        var f = Build(new ResumableFactory { PtyStyle = true }, time: new RetryElapsingTime(retry), server: server);
        await using var _ = f.Orch;
        f.Orch.HandoffSuccessorWindow = TimeSpan.FromMilliseconds(200);
        f.Orch.HandoffSuccessorRetry  = retry;
        Entry(f, "unreached-1");
        var continued = 0;
        f.Orch.ContinueEntry = (_, _, _) => {
            Interlocked.Increment(ref continued);
            return Task.FromResult(ResumeOutcome.Interrupted);
        };

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(server.ResumeBegins.Count).IsGreaterThan(1);
        await Assert.That(f.Factory.Contexts).IsEmpty();
        await Assert.That(continued).IsEqualTo(0);
        var after = f.Orch.ResumeLedger!.TryRead("unreached-1")!;
        await Assert.That((after.State, after.LastError)).IsEqualTo((ResumeState.Interrupted, "source_lease_unreachable"));
    }

    /// <summary>A silently resumed agent is waiting from the moment anything can reach it, so a turn that starts
    /// while the resume is still registering is not overwritten as waiting.</summary>
    [Test]
    public async Task A_turn_that_starts_while_a_silent_resume_registers_stays_working() {
        var server = new CaptureServerConnection {
            AgentRegisteredEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            AgentRegisteredGate    = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var f = Build(new ResumableFactory { PtyStyle = true, ResumesIdle = true }, server: server);
        await using var _ = f.Orch;
        Entry(f, "resume-busy", awaitingInput: true);

        f.Orch.LoadResumeLedger();
        var resuming = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await server.AgentRegisteredEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        f.Orch.GetAgentForTest("resume-busy")!.ActivityClock.SetAwaitingInput(false);
        server.AgentRegisteredGate.SetResult();
        await resuming;

        await Assert.That(f.Orch.GetAgentForTest("resume-busy")!.ActivityClock.AwaitingInput).IsFalse();
    }

    /// <summary>A group participant's turns are the group's to give: a restart nudge would run a turn nobody asked for, and
    /// its group would read the nudge as the user's message. Mid-turn or idle, it comes back with no prompt.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_group_participant_resumes_without_a_nudge(bool awaitingInput) {
        var f = Build(new ResumableFactory { PtyStyle = true, ResumesIdle = true, LostWork = true });
        await using var _ = f.Orch;
        Entry(f, "participant-1", awaitingInput: awaitingInput, contextTools: ["read_log", "post_reply"]);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);
        var agent = f.Orch.GetAgentForTest("participant-1")!;
        await Task.Delay(f.Config.ResumeReadinessWindow * 2);

        await Assert.That(f.Factory.Contexts.Single().Prompt).IsEqualTo("");
        await Assert.That(((FakeHostedAgentRuntime) agent.Runtime).UserInputs).IsEmpty();
        await Assert.That(agent.ActivityClock.AwaitingInput).IsTrue();
    }

    /// <summary>A group member resumes with no prompt even on a runtime that would otherwise need a first turn, such as
    /// Codex's app-server, so nothing will start a turn on it: it must come back waiting, not working.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_group_member_on_a_runtime_that_needs_a_first_turn_comes_back_waiting(bool awaitingInput) {
        var f = Build(new ResumableFactory { ResumesIdle = false });
        await using var _ = f.Orch;
        Entry(f, "participant-acp", awaitingInput: awaitingInput, contextTools: ["read_log", "post_reply"]);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Factory.Contexts.Single().Prompt).IsEqualTo("");
        await Assert.That(f.Orch.GetAgentForTest("participant-acp")!.ActivityClock.AwaitingInput).IsTrue();
    }

    /// <summary>A group member's turn cut by the restart is still the group's turn in flight, so its vendor is asked to
    /// answer it again; any other agent learns of a cut turn from the nudge.</summary>
    [Test]
    [Arguments(true, true)]
    [Arguments(false, false)]
    public async Task Only_a_group_member_resumes_set_to_rerun_a_turn_the_restart_cut(bool grouped, bool reruns) {
        var f = Build(new ResumableFactory { PtyStyle = true, ResumesIdle = true });
        await using var _ = f.Orch;
        Entry(f, "resume-cut", awaitingInput: false, contextTools: grouped ? ["read_log", "post_reply"] : null);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Factory.Contexts.Single().RerunsCutTurn).IsEqualTo(reruns);
    }

    /// <summary>The vendor records the work a restart cut off but starts no turn on it, and only it knows about
    /// background shells, so the nudge goes out after all, whether its record or its resumed runtime reports it.</summary>
    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task A_silent_resume_sends_the_nudge_when_the_vendor_reports_lost_work(bool fromRecord, bool fromRuntime) {
        var f = Build(new ResumableFactory { PtyStyle = true, ResumesIdle = true, LostWork = fromRecord, RuntimeLostWork = fromRuntime });
        await using var _ = f.Orch;
        var entry = Entry(f, "resume-lost", awaitingInput: true);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var runtime = (FakeHostedAgentRuntime) f.Orch.GetAgentForTest("resume-lost")!.Runtime;
        await Assert.That(f.Factory.Contexts.Single().Prompt).IsEqualTo("");
        await Assert.That(runtime.UserInputs).IsEquivalentTo([ResumeNudge.Build(entry.ResumingAt!.Value, "build the thing")]);
    }

    /// <summary>A slow start writes its notices, and discovery links the transcript, after the readiness window.</summary>
    [Test]
    public async Task Lost_work_reported_after_the_readiness_window_still_gets_the_nudge() {
        var f = Build(new ResumableFactory { PtyStyle = true, ResumesIdle = true });
        await using var _ = f.Orch;
        Entry(f, "resume-slow", awaitingInput: true);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var runtime = (FakeHostedAgentRuntime) f.Orch.GetAgentForTest("resume-slow")!.Runtime;
        await Assert.That(runtime.UserInputs).IsEmpty();

        f.Factory.LostWork = true;
        await WaitHarness.PollUntilAsync(() => runtime.UserInputs.Count == 1);
    }

    /// <summary>An idle agent has nothing to report, so the looking has to end by itself.</summary>
    [Test]
    public async Task An_agent_with_nothing_lost_is_only_looked_at_for_a_while() {
        var f = Build(new ResumableFactory { PtyStyle = true, ResumesIdle = true });
        await using var _ = f.Orch;
        Entry(f, "resume-idle", awaitingInput: true);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await WaitHarness.PollUntilAsync(() => f.Factory.LostWorkScans == AgentOrchestrator.LostWorkScans);
        await Task.Delay(f.Config.ResumeReadinessWindow * 2);

        await Assert.That(f.Factory.LostWorkScans).IsEqualTo(AgentOrchestrator.LostWorkScans);
    }

    [Test]
    public async Task A_silent_resume_with_no_lost_work_stays_silent() {
        var f = Build(new ResumableFactory { PtyStyle = true, ResumesIdle = true });
        await using var _ = f.Orch;
        Entry(f, "resume-quiet", awaitingInput: true);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var runtime = (FakeHostedAgentRuntime) f.Orch.GetAgentForTest("resume-quiet")!.Runtime;
        await Assert.That(runtime.UserInputs).IsEmpty();
        await Assert.That(f.Orch.GetAgentForTest("resume-quiet")!.ActivityClock.AwaitingInput).IsTrue();
    }

    /// <summary>Whoever gave it that turn outranks a nudge, which would only land in the middle of it.</summary>
    [Test]
    public async Task An_agent_already_on_a_turn_is_not_nudged_for_lost_work() {
        var server = new CaptureServerConnection {
            AgentRegisteredGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            AgentRegisteredEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var f = Build(new ResumableFactory { PtyStyle = true, ResumesIdle = true, LostWork = true }, server: server);
        await using var _ = f.Orch;
        Entry(f, "resume-taken", awaitingInput: true);

        f.Orch.LoadResumeLedger();
        var resuming = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await server.AgentRegisteredEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        f.Orch.GetAgentForTest("resume-taken")!.ActivityClock.SetAwaitingInput(false);
        server.AgentRegisteredGate.SetResult();
        await resuming;

        var runtime = (FakeHostedAgentRuntime) f.Orch.GetAgentForTest("resume-taken")!.Runtime;
        await Assert.That(runtime.UserInputs).IsEmpty();
    }

    /// <summary>A stop that lands while the launch waits on its registration stands: the launch does not report the
    /// stopping agent Running after it.</summary>
    [Test]
    public async Task A_stop_during_registration_is_not_followed_by_running() {
        var server = new CaptureServerConnection {
            AgentRegisteredEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            AgentRegisteredGate    = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var f = Build(server: server);
        await using var _ = f.Orch;
        Entry(f, "stopped-early");

        f.Orch.LoadResumeLedger();
        var resuming = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await server.AgentRegisteredEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var agent = f.Orch.GetAgentForTest("stopped-early")!;
        var stop  = f.Orch.HandleServerStopAgentForTest("stopped-early");
        await WaitHarness.PollUntilAsync(() => agent.StopRequested);
        server.AgentRegisteredGate.SetResult();
        await WaitHarness.WaitBoundedAsync(stop, "the stop");
        await WaitHarness.WaitBoundedAsync(resuming, "the resume lane");

        await Assert.That(server.StatusChangedCalls).DoesNotContain(("stopped-early", "Running"));
    }

    /// <summary>A message mid-delivery leaves the agent waiting until its write lands, so the check before the
    /// delivery section passes. The wait ends inside the section here: a check anywhere earlier cannot see it.</summary>
    [Test]
    public async Task A_message_that_overtakes_the_nudge_keeps_it_out_of_the_turn_it_started() {
        var f = Build(new ResumableFactory { PtyStyle = true, ResumesIdle = true, LostWork = true });
        await using var _ = f.Orch;
        Entry(f, "resume-overtaken", awaitingInput: true);
        f.Orch.SendInputBeforeWriteHookForTest = () => {
            f.Orch.GetAgentForTest("resume-overtaken")!.ActivityClock.SetAwaitingInput(false);

            return Task.CompletedTask;
        };

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var runtime = (FakeHostedAgentRuntime) f.Orch.GetAgentForTest("resume-overtaken")!.Runtime;
        await Assert.That(runtime.UserInputs).IsEmpty();
    }

    /// <summary>A delivery lasts as long as a dialog on screen does, so a resume that waited for its nudge would hold
    /// a lane slot for that long: two such agents would stop every later resume.</summary>
    [Test]
    public async Task A_nudge_held_up_in_delivery_leaves_the_resume_free_to_finish() {
        var f = Build(new ResumableFactory { PtyStyle = true, ResumesIdle = true, LostWork = true });
        await using var _ = f.Orch;
        Entry(f, "resume-dialog", awaitingInput: true);
        var dialogCloses = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Orch.SendInputBeforeWriteHookForTest = () => dialogCloses.Task;

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        var runtime = (FakeHostedAgentRuntime) f.Orch.GetAgentForTest("resume-dialog")!.Runtime;
        await Assert.That(runtime.UserInputs).IsEmpty();

        dialogCloses.SetResult();
        await WaitHarness.PollUntilAsync(() => runtime.UserInputs.Count == 1);
    }

    [Test]
    public async Task A_resuming_entry_relaunches_under_its_agent_id_with_the_vendor_session_and_nudge() {
        var f = Build();
        await using var _ = f.Orch;
        var entry = Entry(f, "resume-1");
        f.Orch.ResumeLedger!.Write(entry with { TranscriptPath = "/transcripts/resume-1.jsonl" });
        await File.WriteAllBytesAsync(f.Orch.ResumeLedger!.RingPath("resume-1"), "earlier output"u8.ToArray());

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var ctx = f.Factory.Contexts.Single();
        await Assert.That(ctx.AgentId).IsEqualTo("resume-1");
        await Assert.That(ctx.ResumeSessionId).IsEqualTo("vendor-session-1");
        await Assert.That(ctx.RequestedTransport).IsEqualTo(entry.Transport);
        await Assert.That(ctx.Prompt).IsEqualTo(ResumeNudge.Build(entry.ResumingAt!.Value, "build the thing"));
        await Assert.That(ctx.Worktree.Path).IsEqualTo(entry.Launch.WorktreePath);
        await Assert.That(ctx.Worktree.Branch).IsEqualTo("capacitor/custom-resume-1");
        await Assert.That(ctx.Worktree.SourceRepo).IsEqualTo(f.Repo);
        await Assert.That(ctx.Worktree.IsStandalone).IsFalse();

        var agent = f.Orch.GetAgentForTest("resume-1");
        await Assert.That(agent).IsNotNull();
        await Assert.That(f.Server.LaunchFailedCalls).IsEmpty();

        var after = f.Orch.ResumeLedger!.TryRead("resume-1")!;
        await Assert.That(after.State).IsEqualTo(ResumeState.Running);
        await Assert.That(after.Launch.Prompt).IsEqualTo("build the thing");
        await Assert.That(after.DaemonInstanceId).IsEqualTo("instance-now");
        await Assert.That(after.StartedAt?.UtcDateTime).IsEqualTo(agent!.CreatedAt);
        await Assert.That(agent.TranscriptPath).IsNull();
        await Assert.That(after.TranscriptPath).IsEqualTo("/transcripts/resume-1.jsonl");
        await Assert.That(agent.ResumePending).IsFalse();

        var buffered = System.Text.Encoding.UTF8.GetString(agent.OutputBuffer.Snapshot());
        await Assert.That(buffered).StartsWith("earlier output");
        await Assert.That(File.Exists(f.Orch.ResumeLedger!.RingPath("resume-1"))).IsFalse();

        var consentLog = await File.ReadAllTextAsync(
            Path.Combine(f.Config.Store.StateDirectory(f.Config.Name), "consent-decisions.jsonl"));
        await Assert.That(consentLog).Contains("\"agent_id\":\"resume-1\"");
        await Assert.That(consentLog).Contains("\"source\":\"resume\"");
        await Assert.That(f.Orch.ResumingClaims()).IsEmpty();
    }

    /// <summary>A resumed run is a new run: its epoch replaces the predecessor's, and no end committed for
    /// the predecessor's run carries over.</summary>
    [Test]
    public async Task A_resumed_entry_records_its_own_epoch_and_no_committed_end() {
        var f = Build();
        await using var _ = f.Orch;
        var entry = Entry(f, "resume-epoch");
        f.Orch.ResumeLedger!.Write(entry with { RunEpoch = "epoch-old", LaunchEpoch = "epoch-old" });

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var after = f.Orch.ResumeLedger!.TryRead("resume-epoch")!;
        await Assert.That(after.RunEpoch).IsEqualTo(f.Orch.DaemonEpochForTest);
        await Assert.That(after.LaunchEpoch).IsEqualTo("epoch-old");
        await Assert.That(after.EndCommittedAt).IsNull();
    }

    /// <summary>A start title cut from the prompt stays a placeholder on resume: re-registered as the caller's,
    /// it would outrank the title the session has since been given.</summary>
    [Test]
    public async Task A_resumed_prompt_cut_title_registers_as_derived() {
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "resume-derived", title: "build the thing", titleDerived: true);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var agent = f.Orch.GetAgentForTest("resume-derived")!;
        await Assert.That(agent.StartTitle).IsEqualTo(new AgentStartTitle("build the thing", Derived: true));
        await Assert.That(f.Orch.ResumeLedger!.TryRead("resume-derived")!.Launch.TitleDerived ?? false).IsTrue();
    }

    /// A resumed agent's own prompt is the nudge. Its title comes back as the entry recorded it, and
    /// the title resolver judges echoes against, and generates from, the prompt the session was
    /// launched with.
    [Test]
    public async Task A_resumed_agent_shows_the_entrys_title_and_titles_from_its_launch_prompt() {
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "resume-titled", title: "PONG reply test", titleDerived: true);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var agent = f.Orch.GetAgentForTest("resume-titled")!;
        await Assert.That(agent.ResolvedTitle ?? agent.Title).IsEqualTo("PONG reply test");
        await Assert.That(agent.Prompt).IsNotEqualTo("build the thing");
        var view = f.Orch.SnapshotAgentsForTitles().Single(v => v.Id == "resume-titled");
        await Assert.That(view.Prompt).IsEqualTo("build the thing");
        await Assert.That(view.Resumed).IsTrue();
    }

    [Test]
    public async Task A_resumed_explicit_title_stays_the_callers() {
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "resume-explicit", title: "Named by the caller", titleDerived: false);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var agent = f.Orch.GetAgentForTest("resume-explicit")!;
        await Assert.That(agent.StartTitle).IsEqualTo(new AgentStartTitle("Named by the caller", Derived: false));
    }

    /// <summary>An entry without the flag cannot say which kind its title is, so it resumes as derived: a resumed
    /// session already holds its start title, and a placeholder never displaces it.</summary>
    [Test]
    public async Task A_resumed_title_without_the_flag_registers_as_derived() {
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "resume-legacy", title: "build the thing", titleDerived: null);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var agent = f.Orch.GetAgentForTest("resume-legacy")!;
        await Assert.That(agent.StartTitle).IsEqualTo(new AgentStartTitle("build the thing", Derived: true));
    }

    /// <summary>A native resume keeps its agent id, so an agent that was itself a successor goes on naming the agent it
    /// continued, the last one its ledger inherited; an agent that inherited nothing names none.</summary>
    [Test]
    [Arguments("", null)]
    [Arguments("first-agent,previous-agent", "previous-agent")]
    public async Task A_native_resume_announces_the_agent_its_ledger_says_it_continues(string inherited, string? continues) {
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "resume-lineage", inherited: inherited.Length == 0 ? null : inherited.Split(','));

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Server.AgentRegisteredContinues.Single(r => r.AgentId == "resume-lineage").ContinuesAgentId)
            .IsEqualTo(continues);
    }

    /// <summary>A native resume names the session it reopened on its launch registration, flagged as the first, and on
    /// every re-announcement after a reconnect, unflagged, so a restarted server can learn it again.</summary>
    [Test]
    public async Task A_native_resume_announces_its_session_first_on_launch_then_on_every_reannouncement() {
        var f = Build(new ResumableFactory { PtyStyle = true });
        await using var _ = f.Orch;
        Entry(f, "resume-announce");

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await f.Orch.ReRegisterAgentsAsync();
        await f.Orch.ReRegisterAgentsAsync();

        await Assert.That(f.Server.AgentRegisteredResumes.Where(r => r.AgentId == "resume-announce").Select(r => (r.ResumedSessionId, r.FirstAnnounce)))
            .IsEquivalentTo(new (string?, bool)[] { ("session-resume-announce", true), ("session-resume-announce", false), ("session-resume-announce", false) },
                            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    /// <summary>A reconnect between publishing the resumed agent and its launch registration's answer re-announces it
    /// flagged as the first too: the server records the incarnation on whichever arrives first and reopens only on a
    /// flagged one, so an unflagged re-announcement landing first would use the resume up. Once an answer lands, later
    /// re-announcements are unflagged.</summary>
    [Test]
    public async Task A_reannouncement_before_the_launch_registration_is_answered_is_flagged_first() {
        var f = Build(new ResumableFactory { PtyStyle = true });
        await using var _ = f.Orch;
        Entry(f, "resume-race");
        var launchHeld = new TaskCompletionSource();
        f.Server.AgentRegisteredEntered = new TaskCompletionSource();
        f.Server.AgentRegisteredGate    = launchHeld;

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await f.Server.AgentRegisteredEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        f.Server.AgentRegisteredGate = null;

        await f.Orch.ReRegisterAgentsAsync();
        launchHeld.SetResult();
        await lane;
        await f.Orch.ReRegisterAgentsAsync();

        await Assert.That(f.Server.AgentRegisteredResumes.Where(r => r.AgentId == "resume-race").Select(r => (r.ResumedSessionId, r.FirstAnnounce)))
            .IsEquivalentTo(new (string?, bool)[] { ("session-resume-race", true), ("session-resume-race", true), ("session-resume-race", false) },
                            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    /// <summary>A server that refuses a re-announcement for its connection read nothing it carried, so the next
    /// re-announcement before the launch registration is answered is still flagged as the first.</summary>
    [Test]
    public async Task A_reannouncement_refused_for_its_connection_leaves_the_next_flagged_first() {
        var f = Build(new ResumableFactory { PtyStyle = true });
        await using var _ = f.Orch;
        Entry(f, "resume-displaced");
        var launchHeld = new TaskCompletionSource();
        f.Server.AgentRegisteredEntered = new TaskCompletionSource();
        f.Server.AgentRegisteredGate    = launchHeld;

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await f.Server.AgentRegisteredEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        f.Server.AgentRegisteredGate = null;

        f.Server.RegistrationResponse = _ => new AgentRegisteredResponse(false, "not_a_daemon");
        await f.Orch.ReRegisterAgentsAsync();
        f.Server.RegistrationResponse = null;
        await f.Orch.ReRegisterAgentsAsync();
        launchHeld.SetResult();
        await lane;

        await Assert.That(f.Server.AgentRegisteredResumes.Where(r => r.AgentId == "resume-displaced").Select(r => r.FirstAnnounce))
            .IsEquivalentTo(new[] { true, true, true }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    /// <summary>A resume refused for its connection keeps its agent when the registration after the connection's
    /// recovery takes it within the readiness window. The server read nothing the refused one carried, so the
    /// recovery's announcement is still flagged as the first.</summary>
    [Test]
    public async Task A_resume_refused_for_its_connection_keeps_its_agent_once_a_registration_takes_it() {
        var f = Build(new ResumableFactory { PtyStyle = true }, c => c.ResumeReadinessWindow = TimeSpan.FromSeconds(1));
        await using var _ = f.Orch;
        Entry(f, "resume-launch-displaced");
        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls   = 0;
        f.Server.RegistrationResponse = _ => {
            if (Interlocked.Increment(ref calls) != 1) return null;

            refused.TrySetResult();

            return new AgentRegisteredResponse(false, "not_a_daemon");
        };
        var continued = 0;
        f.Orch.ContinueEntry = (_, _, _) => {
            Interlocked.Increment(ref continued);
            return Task.FromResult(ResumeOutcome.Interrupted);
        };

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await refused.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await f.Orch.ReRegisterAgentsAsync();
        await lane;
        await f.Orch.ReRegisterAgentsAsync();

        await Assert.That(continued).IsEqualTo(0);
        await Assert.That(f.Orch.GetAgentForTest("resume-launch-displaced")).IsNotNull();
        await Assert.That(f.Orch.ResumeLedger!.TryRead("resume-launch-displaced")!.LastError).IsNull();
        await Assert.That(f.Server.AgentRegisteredResumes.Where(r => r.AgentId == "resume-launch-displaced").Select(r => r.FirstAnnounce))
            .IsEquivalentTo(new[] { true, true, false }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    /// <summary>A registration a server without the acked method took answered nothing, so the next one, after a
    /// reconnect to a server that may now read the resume, is still flagged as the first.</summary>
    [Test]
    public async Task A_legacy_registration_leaves_the_next_announcement_flagged_first() {
        var f = Build(new ResumableFactory { PtyStyle = true });
        await using var _ = f.Orch;
        Entry(f, "resume-legacy-server");
        var calls = 0;
        f.Server.RegistrationResponse = _ => ++calls == 1 ? AgentRegisteredResponse.Unanswered : null;

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await f.Orch.ReRegisterAgentsAsync();
        await f.Orch.ReRegisterAgentsAsync();

        await Assert.That(f.Server.AgentRegisteredResumes.Where(r => r.AgentId == "resume-legacy-server").Select(r => r.FirstAnnounce))
            .IsEquivalentTo(new[] { true, true, false }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    /// <summary>Once the agent runs another session, the one its resume reopened is no longer announced.</summary>
    [Test]
    public async Task A_resumed_agent_that_moves_to_another_session_stops_announcing_the_reopened_one() {
        var f = Build(new ResumableFactory { PtyStyle = true });
        await using var _ = f.Orch;
        Entry(f, "resume-cleared");

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);
        f.Orch.GetAgentForTest("resume-cleared")!.SessionId = "session-after-clear";
        await f.Orch.ReRegisterAgentsAsync();

        await Assert.That(f.Server.AgentRegisteredResumes.Last(r => r.AgentId == "resume-cleared"))
            .IsEqualTo(("resume-cleared", (string?)null, false));
    }

    /// <summary>A stop that missed the live table while the resume published finds the agent inside the
    /// discard's lock: nothing is discarded, and the agent comes back to be stopped as live.</summary>
    [Test]
    public async Task A_discard_of_a_published_resume_hands_back_the_live_agent() {
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "resume-live");

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var discard = f.Orch.DiscardResumeEntry("resume-live");

        await Assert.That(discard.Discarded).IsFalse();
        await Assert.That(discard.Live).IsSameReferenceAs(f.Orch.GetAgentForTest("resume-live"));
        await Assert.That(f.Orch.ResumeLedger!.TryRead("resume-live")).IsNotNull();
    }

    [Test]
    [ExcludeOn(OS.Windows), System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task A_discard_whose_delete_fails_keeps_the_candidate_listed() {
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "resume-ro");
        f.Orch.LoadResumeLedger();
        var dir  = Path.GetDirectoryName(f.Orch.ResumeLedger!.EntryPath("resume-ro"))!;
        var mode = File.GetUnixFileMode(dir);
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        bool discarded;

        try {
            discarded = f.Orch.TryDiscardResumeEntry("resume-ro");
        } finally {
            File.SetUnixFileMode(dir, mode);
        }

        await Assert.That(discarded).IsFalse();
        await Assert.That(f.Orch.ResumeLedger!.TryRead("resume-ro")).IsNotNull();
        await Assert.That(f.Orch.LedgerOnlyAgents().Select(r => r.Entry.AgentId)).Contains("resume-ro");
        await Assert.That(f.Orch.ResumingClaims().Select(c => c.AgentId)).Contains("resume-ro");
    }

    /// <summary>An unreadable ledger leaves the keep-sets empty, so the boot must know not to sweep against them.</summary>
    [Test]
    [ExcludeOn(OS.Windows), System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task LoadResumeLedger_reports_an_unreadable_ledger() {
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "unreadable-1");
        var dir  = Path.GetDirectoryName(f.Orch.ResumeLedger!.RingPath("unreadable-1"))!;
        var mode = File.GetUnixFileMode(dir);
        File.SetUnixFileMode(dir, UnixFileMode.None);

        try {
            await Assert.That(f.Orch.LoadResumeLedger()).IsFalse();
            await Assert.That(f.Orch.LedgerWorktreePaths()).IsEmpty();
        } finally {
            File.SetUnixFileMode(dir, mode);
        }

        await Assert.That(f.Orch.LoadResumeLedger()).IsTrue();
        await Assert.That(f.Orch.LedgerWorktreePaths().Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_resumed_claude_agent_keeps_its_permission_mode() {
        var f = Build(new ResumableFactory { Vendor = "claude", PtyStyle = true });
        await using var _ = f.Orch;
        Entry(f, "resume-plan", vendor: "claude", permissionMode: "plan");

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Factory.Contexts.Single().PermissionMode).IsEqualTo("plan");
    }

    [Test]
    public async Task A_resumed_pty_agent_publishes_the_ledgers_session_ids_before_any_discovery() {
        var f = Build(new ResumableFactory { PtyStyle = true });
        await using var _ = f.Orch;
        Entry(f, "resume-pty");

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var agent = f.Orch.GetAgentForTest("resume-pty")!;
        await Assert.That(agent.SessionId).IsEqualTo("session-resume-pty");
        await Assert.That(agent.VendorSession).IsEqualTo("vendor-session-1");
    }

    /// <summary>A runtime whose resume takes something other than the session id records that token, and
    /// the next resume of the entry hands it back.</summary>
    [Test]
    public async Task A_runtimes_resume_token_is_recorded_and_handed_to_the_next_resume() {
        var f = Build(new ResumableFactory { ResumeToken = "/sessions/pi-1.jsonl" });
        await using var _ = f.Orch;
        Entry(f, "pi-1");

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Orch.GetAgentForTest("pi-1")!.VendorSession).IsEqualTo("/sessions/pi-1.jsonl");
        var recorded = f.Orch.ResumeLedger!.TryRead("pi-1")!;
        await Assert.That(recorded.VendorSession).IsEqualTo("/sessions/pi-1.jsonl");

        var next = Build(new ResumableFactory { ResumeToken = "/sessions/pi-1.jsonl" });
        await using var __ = next.Orch;
        next.Orch.ResumeLedger!.Write(recorded with { State = ResumeState.Resuming, ResumingAt = recorded.UpdatedAt });

        next.Orch.LoadResumeLedger();
        await next.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(next.Factory.Contexts.Single().ResumeSessionId).IsEqualTo("/sessions/pi-1.jsonl");
    }

    [Test]
    public async Task Claims_list_non_private_candidates_only() {
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "shared-1");
        Entry(f, "private-1", isPrivate: true);

        f.Orch.LoadResumeLedger();

        var claims = f.Orch.ResumingClaims();
        await Assert.That(claims.Length).IsEqualTo(1);
        await Assert.That(claims[0]).IsEqualTo(new ResumingAgentClaim("shared-1", "instance-old", "session-shared-1"));
        await Assert.That(f.Orch.BuildStatusReport().ResumingAgents).IsEquivalentTo(claims);
    }

    [Test]
    public async Task Entries_older_than_the_age_cap_become_interrupted_too_old() {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 17, 12, 0, 0, TimeSpan.Zero));
        var f = Build(time: time);
        await using var _ = f.Orch;
        Entry(f, "old-1", state: ResumeState.Running, at: time.GetUtcNow() - TimeSpan.FromDays(2));
        f.Config.Store.EnsureDirectory();
        var heartbeat = f.Config.Store.HeartbeatPath(f.Config.Name);
        await File.WriteAllBytesAsync(heartbeat, []);
        File.SetLastWriteTimeUtc(heartbeat, (time.GetUtcNow() - TimeSpan.FromDays(2)).UtcDateTime);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var entry = f.Orch.ResumeLedger!.TryRead("old-1")!;
        await Assert.That(entry.State).IsEqualTo(ResumeState.Interrupted);
        await Assert.That(entry.LastError).IsEqualTo("too_old");
        await Assert.That(f.Factory.Contexts).IsEmpty();
        await Assert.That(f.Orch.ResumingClaims()).IsEmpty();
    }

    /// <summary>A run this daemon did not launch is reported with no holding process: the server holds the ledger's
    /// process unless a resume claim re-stamped it, which the ledger cannot tell, and a wrong id hides the failure.
    /// The current process's id is never one the server holds for it.</summary>
    [Test]
    public async Task A_predecessors_run_failed_at_boot_names_no_holding_process() {
        var f = Build(configure: c => c.AutoResume = false);
        await using var _ = f.Orch;
        Entry(f, "off-1", state: ResumeState.Running, predecessor: null, daemonInstanceId: "instance-killed");

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Server.ShutdownReportRunInstances).IsEquivalentTo([("off-1", (string?)null)]);
    }

    /// <summary>A zero age cap means no cap, as the environment knob documents.</summary>
    [Test]
    public async Task A_zero_age_cap_resumes_an_entry_of_any_age() {
        var f = Build(configure: c => c.ResumeMaxAge = TimeSpan.Zero);
        await using var _ = f.Orch;
        Entry(f, "ancient-1", state: ResumeState.Running, at: TimeProvider.System.GetUtcNow() - TimeSpan.FromDays(400));

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Factory.Contexts.Count).IsEqualTo(1);
        await Assert.That(f.Orch.ResumeLedger!.TryRead("ancient-1")!.State).IsEqualTo(ResumeState.Running);
    }

    /// <summary>A heartbeat file outlives the incarnation that wrote it, so an entry written after the
    /// last beat is the newer evidence of life.</summary>
    [Test]
    public async Task A_recent_entry_behind_a_stale_heartbeat_is_resumed() {
        var time = TimeProvider.System;
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "fresh-1", state: ResumeState.Running, at: time.GetUtcNow() - TimeSpan.FromSeconds(30));
        f.Config.Store.EnsureDirectory();
        var heartbeat = f.Config.Store.HeartbeatPath(f.Config.Name);
        await File.WriteAllBytesAsync(heartbeat, []);
        File.SetLastWriteTimeUtc(heartbeat, (time.GetUtcNow() - f.Config.ResumeMaxAge - TimeSpan.FromHours(1)).UtcDateTime);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Factory.Contexts.Single().AgentId).IsEqualTo("fresh-1");
        await Assert.That(f.Orch.ResumeLedger!.TryRead("fresh-1")!.State).IsNotEqualTo(ResumeState.Interrupted);
    }

    [Test]
    public async Task Auto_resume_off_interrupts_everything_and_launches_nothing() {
        var f = Build(configure: c => c.AutoResume = false);
        await using var _ = f.Orch;
        Entry(f, "off-1");
        Entry(f, "off-2", state: ResumeState.Running);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        foreach (var id in new[] { "off-1", "off-2" }) {
            var entry = f.Orch.ResumeLedger!.TryRead(id)!;
            await Assert.That(entry.State).IsEqualTo(ResumeState.Interrupted);
            await Assert.That(entry.LastError).IsEqualTo("auto_resume_off");
            await Assert.That(f.Server.ShutdownReports.Select(r => (r.AgentId, r.Status, r.Reason)))
                .Contains((id, "Failed", "resume_failed:auto_resume_off"));
        }

        await Assert.That(f.Factory.Contexts).IsEmpty();
        await Assert.That(f.Orch.ResumingClaims()).IsEmpty();
    }

    [Test]
    public async Task A_missing_worktree_interrupts_with_worktree_missing() {
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "gone-1", worktree: Tmp.PathTo("never-created"));

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var entry = f.Orch.ResumeLedger!.TryRead("gone-1")!;
        await Assert.That(entry.State).IsEqualTo(ResumeState.Interrupted);
        await Assert.That(entry.LastError).IsEqualTo("worktree_missing");
        await Assert.That(f.Factory.Contexts).IsEmpty();
    }

    [Test]
    public async Task An_unresolved_predecessor_process_interrupts_with_predecessor_process_unresolved() {
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "ambiguous-1");
        f.Orch.WritePidRecordForTest(new AgentPidRecord(
            "ambiguous-1", 999_999, "", PidIdentityKind.IdentityUnavailable, "Default", "cursor", null, null,
            f.Orch.DaemonIdForTest, "previous-epoch", TimeProvider.System.GetUtcNow()));

        f.Orch.LoadResumeLedger();

        var entry = f.Orch.ResumeLedger!.TryRead("ambiguous-1")!;
        await Assert.That(entry.State).IsEqualTo(ResumeState.Interrupted);
        await Assert.That(entry.LastError).IsEqualTo("predecessor_process_unresolved");
        await Assert.That(f.Orch.ResumingClaims()).IsEmpty();
    }

    /// <summary>Once the reaper proves the old process gone, the entry it blocked at boot resumes with no retry.</summary>
    [Test]
    public async Task An_entry_blocked_on_its_predecessor_resumes_once_the_reaper_clears_it() {
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "ambiguous-3");
        f.Orch.WritePidRecordForTest(new AgentPidRecord(
            "ambiguous-3", 999_999, "", PidIdentityKind.IdentityUnavailable, "Default", "cursor", null, null,
            f.Orch.DaemonIdForTest, "previous-epoch", TimeProvider.System.GetUtcNow()));

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await Assert.That(f.Factory.Contexts).IsEmpty();

        await f.Orch.ReapOrphansOnceAsync();

        await WaitHarness.PollUntilAsync(() => f.Factory.Contexts.Count == 1);
        await Assert.That(f.Orch.ResumeLedger!.TryRead("ambiguous-3")!.State).IsNotEqualTo(ResumeState.Interrupted);
    }

    /// <summary>The reaper could not prove the old process gone, so an operator's retry would run a second
    /// process on the session.</summary>
    [Test]
    public async Task A_retry_is_refused_while_the_predecessor_process_is_unresolved() {
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "ambiguous-2", state: ResumeState.Interrupted);
        f.Orch.WritePidRecordForTest(new AgentPidRecord(
            "ambiguous-2", 999_999, "", PidIdentityKind.IdentityUnavailable, "Default", "cursor", null, null,
            f.Orch.DaemonIdForTest, "previous-epoch", TimeProvider.System.GetUtcNow()));

        var ack = await f.Orch.ResumeInterruptedAsync("ambiguous-2", CancellationToken.None);

        await Assert.That(ack).IsEqualTo("blocked:predecessor_process_unresolved");
        await Assert.That(f.Orch.ResumeLedger!.TryRead("ambiguous-2")!.State).IsEqualTo(ResumeState.Interrupted);
        await Assert.That(f.Orch.ResumingClaims()).IsEmpty();
        await Assert.That(f.Factory.Contexts).IsEmpty();
    }

    /// <summary>A newer daemon wrote the entry; this one cannot know what it means and must not rewrite it.</summary>
    [Test]
    public async Task A_retry_is_refused_for_an_entry_written_by_a_newer_daemon() {
        var f = Build();
        await using var _ = f.Orch;
        var entry = Entry(f, "newer-1", state: ResumeState.Interrupted);
        f.Orch.ResumeLedger!.Write(entry with { SchemaVersion = ResumeLedgerEntry.CurrentSchemaVersion + 1 });

        var ack = await f.Orch.ResumeInterruptedAsync("newer-1", CancellationToken.None);

        await Assert.That(ack).IsEqualTo("blocked:ledger_newer_than_daemon");
        var json = await File.ReadAllTextAsync(f.Orch.ResumeLedger!.EntryPath("newer-1"));
        await Assert.That(json).Contains($"\"schema_version\":{ResumeLedgerEntry.CurrentSchemaVersion + 1}");
        await Assert.That(json).Contains("\"state\":\"interrupted\"");
        await Assert.That(f.Factory.Contexts).IsEmpty();
    }

    [Test]
    public async Task The_lane_runs_at_most_ResumeConcurrency_launches_at_once() {
        var factory = new ResumableFactory { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var f = Build(factory, c => c.ResumeConcurrency = 2);
        await using var _ = f.Orch;
        for (var i = 1; i <= 4; i++) Entry(f, $"lane-{i}");

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await WaitHarness.PollUntilAsync(() => factory.InFlight == 2);
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        await Assert.That(factory.InFlight).IsEqualTo(2);
        await Assert.That(factory.Contexts.Count).IsEqualTo(2);

        factory.Gate.SetResult();
        await WaitHarness.WaitBoundedAsync(lane, "the resume lane");

        await Assert.That(factory.Contexts.Count).IsEqualTo(4);
        await Assert.That(factory.MaxInFlight).IsEqualTo(2);
    }

    /// <summary>A resumed agent is back once it publishes: its readiness window holds no lane slot, so ten kept agents
    /// are all back while the first one's window is still open.</summary>
    [Test]
    public async Task Ten_kept_agents_are_all_back_inside_one_readiness_window() {
        var f = Build(configure: c => {
            c.ResumeReadinessWindow = TimeSpan.FromMinutes(2);
            c.MaxConcurrentAgents   = 0;
        });
        await using var _ = f.Orch;
        for (var i = 1; i <= 10; i++) Entry(f, $"kept-{i}");

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await WaitHarness.PollUntilAsync(() => Enumerable.Range(1, 10).All(i => f.Orch.GetAgentForTest($"kept-{i}") is not null));

        await Assert.That(lane.IsCompleted).IsFalse();
    }

    /// <summary>Concurrent resumes reach the capacity check before either publishes, so the check has
    /// to reserve the slot it grants.</summary>
    [Test]
    public async Task Concurrent_resumes_against_the_last_slot_launch_one_and_interrupt_the_other_for_capacity() {
        var factory = new ResumableFactory { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var f = Build(factory, c => {
            c.ResumeConcurrency   = 2;
            c.MaxConcurrentAgents = 1;
        });
        await using var _ = f.Orch;
        f.Orch.ContinueEntry = (_, _, _) => Task.FromResult(ResumeOutcome.Interrupted);
        Entry(f, "slot-1");
        Entry(f, "slot-2");

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await WaitHarness.PollUntilAsync(() => factory.InFlight >= 1);
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        await Assert.That(factory.InFlight).IsEqualTo(1);

        factory.Gate.SetResult();
        await WaitHarness.WaitBoundedAsync(lane, "the resume lane");

        var launched = factory.Contexts.Single().AgentId;
        var refused  = launched == "slot-1" ? "slot-2" : "slot-1";
        await Assert.That(f.Orch.GetAgentForTest(launched)).IsNotNull();
        await Assert.That(f.Orch.GetAgentForTest(refused)).IsNull();

        var after = f.Orch.ResumeLedger!.TryRead(refused)!;
        await Assert.That(after.State).IsEqualTo(ResumeState.Interrupted);
        await Assert.That(after.LastError).IsEqualTo("daemon_capacity");
    }

    /// <summary>A web-UI stop names an agent this daemon is not running yet; it withdraws the candidate so
    /// the lane never launches it.</summary>
    [Test]
    public async Task A_server_stop_of_a_waiting_candidate_withdraws_it_from_the_lane() {
        var factory = new ResumableFactory { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var f = Build(factory, c => c.ResumeConcurrency = 1);
        await using var _ = f.Orch;
        Entry(f, "wait-1");
        Entry(f, "wait-2");

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await WaitHarness.PollUntilAsync(() => factory.InFlight == 1);
        var running = factory.Contexts.Single().AgentId;
        var waiting = running == "wait-1" ? "wait-2" : "wait-1";

        await f.Orch.HandleServerStopAgentForTest(waiting);
        factory.Gate.SetResult();
        await WaitHarness.WaitBoundedAsync(lane, "the resume lane");

        await Assert.That(factory.Contexts.Select(c => c.AgentId)).IsEquivalentTo([running]);
        await Assert.That(f.Orch.ResumeLedger!.TryRead(waiting)).IsNull();
        await Assert.That(f.Orch.ResumingClaims().Any(c => c.AgentId == waiting)).IsFalse();
    }

    /// <summary>A stop of an entry with nothing in flight removes what a normal stop removes; the entry's
    /// worktree is standalone so the removal needs no git checkout.</summary>
    [Test]
    public async Task A_server_stop_of_a_waiting_candidate_removes_its_worktree_attachments_and_vendor_state() {
        var factory = new ResumableFactory { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var f = Build(factory, c => c.ResumeConcurrency = 1);
        await using var _ = f.Orch;
        var first  = Entry(f, "release-1", standalone: true);
        var second = Entry(f, "release-2", standalone: true);
        Directory.CreateDirectory(f.Orch.AttachmentStore.DirectoryFor("release-1"));
        Directory.CreateDirectory(f.Orch.AttachmentStore.DirectoryFor("release-2"));

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await WaitHarness.PollUntilAsync(() => factory.InFlight == 1);
        var waiting = factory.Contexts.Single().AgentId == "release-1" ? second : first;

        await f.Orch.HandleServerStopAgentForTest(waiting.AgentId);

        await Assert.That(Directory.Exists(waiting.Launch.WorktreePath)).IsFalse();
        await Assert.That(Directory.Exists(f.Orch.AttachmentStore.DirectoryFor(waiting.AgentId))).IsFalse();
        await Assert.That(factory.Released).IsEquivalentTo([waiting.AgentId]);

        factory.Gate.SetResult();
        await WaitHarness.WaitBoundedAsync(lane, "the resume lane");
    }

    /// <summary>A stop while the runtime is still handshaking finds no published agent to mark; the
    /// attempt itself has to give up, or it would publish the agent and rewrite its entry afterwards. The
    /// gate never opens: the stop has to end the start itself.</summary>
    [Test]
    public async Task A_stop_while_the_runtime_handshakes_publishes_nothing_and_writes_no_entry() {
        var factory = new ResumableFactory { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var f = Build(factory);
        await using var _ = f.Orch;
        var entry = Entry(f, "handshake-1", standalone: true);
        var continued = 0;
        f.Orch.ContinueEntry = (_, _, _) => {
            Interlocked.Increment(ref continued);
            return Task.FromResult(ResumeOutcome.Interrupted);
        };

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await WaitHarness.PollUntilAsync(() => factory.InFlight == 1);

        await f.Orch.HandleStopAgent("handshake-1");
        await WaitHarness.WaitBoundedAsync(lane, "the resume lane");

        await Assert.That(f.Orch.GetAgentForTest("handshake-1")).IsNull();
        await Assert.That(f.Orch.ResumeLedger!.TryRead("handshake-1")).IsNull();
        await Assert.That(continued).IsEqualTo(0);
        await Assert.That(f.Server.ShutdownReports.Any(r => r.Reason.StartsWith("resume_failed", StringComparison.Ordinal))).IsFalse();
        await Assert.That(f.Orch.LedgerOnlyAgents()).IsEmpty();
        await Assert.That(Directory.Exists(entry.Launch.WorktreePath)).IsFalse();
    }

    /// <summary>A group agent resumed on boot gets its reserved context server again, under a fresh id.</summary>
    [Test, NotInParallel("LocalPermissionBridgeTests")]
    public async Task A_resumed_entry_with_context_tools_gets_its_context_server_again() {
        var factory = new ResumableFactory { ContextClaims = [HostedVendorCapabilities.ReservedServer] };
        var f = Build(factory, AgentOrchestratorHarness.NameOwnKcap);
        await using var _ = f.Orch;
        await f.Orch.PermissionBridgeForTest.StartAsync(CancellationToken.None);
        Entry(f, "ctx-resume-1", contextTools: [ContextServerWire.ReadLog]);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var server = factory.Contexts.Single().ContextServer!;
        await Assert.That(server.Tools).IsEquivalentTo([ContextServerWire.ReadLog]);
        await Assert.That(f.Orch.GetAgentForTest("ctx-resume-1")!.ContextServer).IsSameReferenceAs(server);
        await Assert.That(f.Orch.PermissionBridgeForTest.ContextTokenCountForTest).IsEqualTo(1);
    }

    /// <summary>A resume withdrawn while its runtime started is abandoned before anything learns of it, and takes its
    /// context token, bridge file and server config with it.</summary>
    [Test, NotInParallel("LocalPermissionBridgeTests")]
    public async Task A_withdrawn_resume_retires_its_context_bridge() {
        var factory = new ResumableFactory {
            ContextClaims = [HostedVendorCapabilities.ReservedServer], IgnoresCancellation = true,
            Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var f = Build(factory, AgentOrchestratorHarness.NameOwnKcap);
        await using var _ = f.Orch;
        var bridge = f.Orch.PermissionBridgeForTest;
        await bridge.StartAsync(CancellationToken.None);
        Entry(f, "ctx-withdrawn-1", standalone: true, contextTools: [ContextServerWire.ReadLog]);

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await WaitHarness.PollUntilAsync(() => factory.InFlight == 1);
        var server = factory.Contexts.Single().ContextServer!;
        await Assert.That(bridge.ContextTokenCountForTest).IsEqualTo(1);

        var stop = f.Orch.HandleStopAgent("ctx-withdrawn-1");
        await ((Task) stop).WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        factory.Gate.SetResult();
        await stop;
        await WaitHarness.WaitBoundedAsync(lane, "the resume lane");

        await Assert.That(f.Orch.GetAgentForTest("ctx-withdrawn-1")).IsNull();
        await Assert.That(bridge.ContextTokenCountForTest).IsEqualTo(0);
        await Assert.That(File.Exists(server.BridgeFile)).IsFalse();
        await Assert.That(File.Exists(server.ConfigPath)).IsFalse();
    }

    /// <summary>The host stop cancels the resume lane before the orchestrator's own shutdown runs, so the
    /// end-agents withdrawal finds neither candidate nor attempt; the entry still has to go.</summary>
    [Test]
    public async Task An_end_agents_shutdown_after_the_lane_was_cancelled_still_deletes_the_entry() {
        var factory = new ResumableFactory { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var f = Build(factory);
        await using var _ = f.Orch;
        Entry(f, "drained-1");
        using var stopping = new CancellationTokenSource();

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(stopping.Token);
        await WaitHarness.PollUntilAsync(() => factory.InFlight == 1);

        f.Orch.ShutdownIntent = ShutdownIntent.EndAgents;
        await stopping.CancelAsync();
        await WaitHarness.WaitBoundedAsync(lane, "the resume lane");
        await f.Orch.DisposeAsync();

        await Assert.That(f.Orch.ResumeLedger!.ReadAll()).IsEmpty();
        await Assert.That(f.Server.LaunchFailedCalls).IsEmpty();
    }

    /// <summary>An end-agents shutdown ends a resumed agent still inside its readiness window, one still starting and a
    /// candidate still waiting for the lane, so none comes back on the next start. The host cancels the lane before the
    /// orchestrator's own shutdown, as it does in the daemon.</summary>
    [Test]
    public async Task An_end_agents_shutdown_during_recovery_leaves_no_ledger_entries() {
        var factory = new ResumableFactory { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), UngatedStarts = 1 };
        var f = Build(factory, c => {
            c.ResumeConcurrency     = 1;
            c.ResumeReadinessWindow = TimeSpan.FromSeconds(30);
        });
        Entry(f, "ending-1");
        Entry(f, "ending-2");
        Entry(f, "ending-3");
        using var stopping = new CancellationTokenSource();

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(stopping.Token);
        await WaitHarness.PollUntilAsync(() => factory.Contexts.Count == 2 && factory.InFlight == 1);

        f.Orch.ShutdownIntent = ShutdownIntent.EndAgents;
        await stopping.CancelAsync();
        await f.Orch.DisposeAsync();
        await WaitHarness.WaitBoundedAsync(lane, "the resume lane");

        await Assert.That(f.Orch.ResumeLedger!.ReadAll()).IsEmpty();
        await Assert.That(f.Factory.Contexts.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_start_that_throws_tries_continue_once_then_interrupts_and_reports_resume_failed() {
        var f = Build(new ResumableFactory { ExitBeforeHandshake = true });
        await using var _ = f.Orch;
        var entry = Entry(f, "fails-1");
        var continued = new ConcurrentQueue<(string AgentId, string Reason, int Attempts)>();
        f.Orch.ContinueEntry = (e, reason, _) => {
            continued.Enqueue((e.AgentId, reason, e.Attempts));
            return Task.FromResult(ResumeOutcome.Interrupted);
        };

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(continued.Single()).IsEqualTo(("fails-1", "runtime_exited", 1));

        var after = f.Orch.ResumeLedger!.TryRead("fails-1")!;
        await Assert.That(after.State).IsEqualTo(ResumeState.Interrupted);
        await Assert.That(after.LastError).IsEqualTo("runtime_exited");
        await Assert.That(after.Attempts).IsEqualTo(1);
        await Assert.That(Directory.Exists(entry.Launch.WorktreePath)).IsTrue();

        await Assert.That(f.Server.ShutdownReports.Select(r => (r.AgentId, r.Status, r.Reason)))
            .Contains(("fails-1", "Failed", "resume_failed:runtime_exited"));
        await Assert.That(f.Orch.ResumingClaims()).IsEmpty();
    }

    /// <summary>A manual retry that lands while a failed run still reports keeps its own candidate: the
    /// failed run's teardown removes only what it registered.</summary>
    [Test]
    public async Task A_retry_during_a_failed_runs_report_keeps_its_candidate() {
        var f = Build(new ResumableFactory { ExitBeforeHandshake = true }, c => c.ResumeConcurrency = 2);
        await using var _ = f.Orch;
        Entry(f, "retry-1");
        f.Orch.ContinueEntry = (_, _, _) => Task.FromResult(ResumeOutcome.Interrupted);
        var report = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Server.ShutdownReportGate = report;

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await WaitHarness.PollUntilAsync(() => { lock (f.Server.ShutdownReports) return f.Server.ShutdownReports.Count == 1; });

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Factory.Gate = start;
        await Assert.That(await f.Orch.ResumeInterruptedAsync("retry-1", CancellationToken.None)).IsEqualTo("resuming");
        await WaitHarness.PollUntilAsync(() => f.Factory.Contexts.Count == 2);

        report.SetResult();
        await WaitHarness.WaitBoundedAsync(lane, "the resume lane");

        await Assert.That(f.Orch.ResumingClaims().Select(c => c.AgentId)).Contains("retry-1");
        await Assert.That(f.Orch.LedgerOnlyAgents().Single(r => r.Entry.AgentId == "retry-1").Status).IsEqualTo("Resuming");

        await Assert.That(f.Orch.TryDiscardResumeEntry("retry-1")).IsTrue();
        start.SetResult();
    }

    /// <summary>The desktop app has no other view of an agent without a process: the status payload lists
    /// each ledger-only entry once, with its launch's identity, its transcript and, when interrupted, the reason.</summary>
    [Test]
    public async Task The_status_snapshot_lists_resuming_and_interrupted_entries_with_the_reason() {
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "resume-1");
        var gone = Entry(f, "gone-1", state: ResumeState.Interrupted);
        f.Orch.ResumeLedger!.Write(gone with {
            LastError = "too_old", HasTerminal = false, TranscriptFormat = TranscriptFormats.Envelopes, TranscriptPath = "/transcripts/gone-1.jsonl"
        });

        f.Orch.LoadResumeLedger();
        var rows = f.Orch.SnapshotAgentsForStatus().ToDictionary(r => r.Id);

        await Assert.That(rows.Count).IsEqualTo(2);
        await Assert.That(rows["resume-1"].Status).IsEqualTo("Resuming");
        await Assert.That(rows["resume-1"].Interruption).IsNull();
        await Assert.That(rows["gone-1"].Status).IsEqualTo("Interrupted");
        await Assert.That(rows["gone-1"].Interruption).IsEqualTo("too_old");
        await Assert.That(rows["gone-1"].SessionId).IsEqualTo("session-gone-1");
        await Assert.That(rows["gone-1"].WorktreePath).IsEqualTo(gone.Launch.WorktreePath);
        await Assert.That(rows["gone-1"].Branch).IsEqualTo("capacitor/custom-gone-1");
        await Assert.That(rows["gone-1"].Title).IsEqualTo("the thing");
        await Assert.That(rows["gone-1"].Vendor).IsEqualTo("cursor");
        await Assert.That(rows["gone-1"].Kind).IsEqualTo("agent");
        await Assert.That(rows["gone-1"].HasTerminal).IsFalse();
        await Assert.That(rows["gone-1"].TranscriptFormat).IsEqualTo(TranscriptFormats.Envelopes);
        await Assert.That(rows["gone-1"].TranscriptPath).IsEqualTo("/transcripts/gone-1.jsonl");
    }

    /// <summary>A borrowed launch's row names its checkout as the live agent's does, so the rail keeps it in place.</summary>
    [Test]
    public async Task A_borrowed_entrys_status_row_reports_the_borrowed_checkout() {
        var f = Build();
        await using var _ = f.Orch;
        var entry = Entry(f, "borrowed-1", state: ResumeState.Interrupted);
        f.Orch.ResumeLedger!.Write(entry with { Launch = entry.Launch with { Work = WorkLocation.BorrowedCwd, WorktreePath = f.Repo } });

        f.Orch.LoadResumeLedger();
        var row = f.Orch.SnapshotAgentsForStatus().Single();

        await Assert.That(row.WorkLocation).IsEqualTo(WorkLocationText.Borrowed);
        await Assert.That(row.BorrowedFrom).IsEqualTo(f.Repo);
        await Assert.That(row.WorktreePath).IsEqualTo(f.Repo);
    }

    /// <summary>An interruption changes nothing else the status payload reads, so it must pulse on its own.</summary>
    [Test]
    public async Task An_interrupted_resume_pulses_the_status_notifier() {
        var f = Build(new ResumableFactory { ThrowsFromSupports = true });
        await using var _ = f.Orch;
        Entry(f, "faults-1");
        f.Orch.LoadResumeLedger();
        var before = f.Orch.StatusNotifierForTest.Version;

        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(f.Orch.StatusNotifierForTest.Version).IsGreaterThan(before);
        await Assert.That(f.Orch.SnapshotAgentsForStatus().Single().Status).IsEqualTo("Interrupted");
    }

    /// <summary>A fault outside the resume's own failure path leaves the entry where <c>kcap agent ls</c>
    /// shows it and <c>kcap agent resume</c> can retry it.</summary>
    [Test]
    public async Task An_unexpected_fault_in_the_lane_interrupts_the_entry_with_the_exception_type() {
        var f = Build(new ResumableFactory { ThrowsFromSupports = true });
        await using var _ = f.Orch;
        Entry(f, "faults-1");

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        var after = f.Orch.ResumeLedger!.TryRead("faults-1")!;
        await Assert.That(after.State).IsEqualTo(ResumeState.Interrupted);
        await Assert.That(after.LastError).IsEqualTo(nameof(InvalidOperationException));
        await Assert.That(f.Orch.LedgerOnlyAgents().Single().State).IsEqualTo($"interrupted ({nameof(InvalidOperationException)})");
        await Assert.That(await f.Orch.ResumeInterruptedAsync("faults-1", CancellationToken.None)).IsEqualTo("resuming");
    }

    /// <summary>The worktree is a standalone copy, so a cleanup that treated the resumed agent as
    /// ended would delete it outright.</summary>
    [Test]
    public async Task A_runtime_that_exits_before_handshake_tries_continue_once_then_interrupts_and_reports_resume_failed() {
        var f = Build(new ResumableFactory { ExitImmediatelyWith = 3 });
        await using var _ = f.Orch;
        var worktree = Tmp.CreateDir("wt-standalone");
        Directory.CreateDirectory(Path.Combine(worktree, ".git"));
        var entry = Entry(f, "exits-1", worktree: worktree, standalone: true);
        var continued = new ConcurrentQueue<(string AgentId, string Reason, int Attempts)>();
        f.Orch.ContinueEntry = (e, reason, _) => {
            continued.Enqueue((e.AgentId, reason, e.Attempts));
            return Task.FromResult(ResumeOutcome.Interrupted);
        };

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await WaitHarness.PollUntilAsync(() => f.Orch.GetAgentForTest("exits-1") is null);

        await Assert.That(continued.Single()).IsEqualTo(("exits-1", "runtime_exited", 1));
        await Assert.That(Directory.Exists(entry.Launch.WorktreePath)).IsTrue();

        var after = f.Orch.ResumeLedger!.TryRead("exits-1")!;
        await Assert.That(after.State).IsEqualTo(ResumeState.Interrupted);
        await Assert.That(after.LastError).IsEqualTo("runtime_exited (exit code 3)");
        await Assert.That(after.Attempts).IsEqualTo(1);

        await Assert.That(f.Server.ShutdownReports.Select(r => (r.AgentId, r.Status, r.Reason)))
            .Contains(("exits-1", "Failed", "resume_failed:runtime_exited"));
        await Assert.That(f.Server.ShutdownReportExitCodes).Contains(("exits-1", 3));
    }

    /// <summary>The server already holds the reopened session's events through its cursor, so the first
    /// new event must land after it: numbered from 0 it would be deduplicated away. The held first turn
    /// goes out only once the server has accepted that event.</summary>
    [Test]
    public async Task A_reopened_acp_session_forwards_from_the_servers_cursor_and_then_releases_its_first_turn() {
        var server = new CaptureServerConnection {
            AcpEventsAckOverride = batch => batch.Length == 0 ? new AcpBatchAck(41, 41) : new AcpBatchAck(batch[^1].Seq, batch[^1].Seq)
        };
        var f = Build(new ResumableFactory { ReopensSession = true }, c => c.ResumeReadinessWindow = TimeSpan.FromSeconds(3), server: server);
        await using var _ = f.Orch;
        Entry(f, "reopen-1");

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);

        await WaitHarness.PollUntilAsync(() => f.Orch.GetAgentForTest("reopen-1")?.AcpForwarder is not null);
        var runtime = f.Factory.LastAcpRuntime!;
        await Assert.That(runtime.ReleaseFirstTurnCalls).IsEqualTo(0);

        runtime.EnvelopesWriter.TryWrite(new AcpEventEnvelope { Kind = AcpEventKind.SystemNote, Text = "reopened" });
        await WaitHarness.PollUntilAsync(() => runtime.ReleaseFirstTurnCalls == 1);
        await WaitHarness.WaitBoundedAsync(lane, "the resume lane");

        var sent = server.AcpEventsCalls.Where(c => c.Envelopes.Length > 0).SelectMany(c => c.Envelopes).ToArray();
        await Assert.That(server.AcpEventsCalls[0].Envelopes).IsEmpty();
        await Assert.That(server.AcpEventsCalls[0].AcpSessionId).IsEqualTo("vendor-session-1");
        await Assert.That(sent.Select(e => e.Seq)).IsEquivalentTo([42L]);
        await Assert.That(sent.Any(e => e.Kind == AcpEventKind.SessionStarted)).IsFalse();
        await Assert.That(f.Orch.ResumeLedger!.TryRead("reopen-1")!.State).IsEqualTo(ResumeState.Running);
    }

    /// <summary>A reopened agent the server refuses on a reconnect before it accepted the session's first event keeps
    /// running with nothing recorded, so its held first turn goes out rather than waiting for an acceptance that
    /// cannot come.</summary>
    [Test]
    public async Task A_reopened_agent_refused_on_reconnect_releases_its_first_turn() {
        var server = new CaptureServerConnection {
            AcpEventsAckOverride = batch => batch.Length == 0 ? new AcpBatchAck(41, 41) : new AcpBatchAck(batch[^1].Seq, batch[^1].Seq)
        };
        var f = Build(new ResumableFactory { ReopensSession = true }, c => c.ResumeReadinessWindow = TimeSpan.FromSeconds(3), server: server);
        await using var _ = f.Orch;
        Entry(f, "refused-1");

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await WaitHarness.PollUntilAsync(() => f.Orch.GetAgentForTest("refused-1")?.AcpForwarder is not null);
        var runtime = f.Factory.LastAcpRuntime!;
        await Assert.That(runtime.ReleaseFirstTurnCalls).IsEqualTo(0);

        server.RegistrationResponse = _ => new AgentRegisteredResponse(false, "superseded");
        await f.Orch.ReRegisterAgentsAsync();

        await WaitHarness.PollUntilAsync(() => runtime.ReleaseFirstTurnCalls == 1);
        await WaitHarness.WaitBoundedAsync(lane, "the resume lane");
    }

    /// <summary>A server that takes nothing the reopened session says — a rejected cursor, a terminal
    /// binding dropping its first event, or no answer inside the readiness window — fails the native resume
    /// before its first turn is sent, so kcap continue cannot repeat anything it did.</summary>
    [Test]
    [Arguments("rejected")]
    [Arguments("terminal")]
    [Arguments("silent")]
    public async Task A_reopened_session_the_server_takes_no_events_for_falls_through_to_continue_without_its_first_turn(string refusal) {
        using var silence = new CancellationTokenSource();
        var server = new CaptureServerConnection {
            AcpEventsAckOverride = _ => refusal == "rejected"
                ? new AcpBatchAck(-1, -1, Rejected: true)
                : new AcpBatchAck(41, 41),
            AcpEventsBlockUntil = refusal == "silent" ? silence : null
        };
        var window = refusal == "silent" ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(30);
        var f = Build(new ResumableFactory { ReopensSession = true }, c => c.ResumeReadinessWindow = window, server: server);
        await using var _ = f.Orch;
        var entry = Entry(f, "terminal-1");
        var continued = new ConcurrentQueue<string>();
        f.Orch.ContinueEntry = (_, reason, _) => {
            continued.Enqueue(reason);
            return Task.FromResult(ResumeOutcome.Interrupted);
        };

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        if (refusal == "terminal") {
            await WaitHarness.PollUntilAsync(() => f.Orch.GetAgentForTest("terminal-1")?.AcpForwarder is not null);
            f.Factory.LastAcpRuntime!.EnvelopesWriter.TryWrite(
                new AcpEventEnvelope { Kind = AcpEventKind.SystemNote, Text = "reopened" });
        }

        await WaitHarness.WaitBoundedAsync(lane, "the resume lane");
        await silence.CancelAsync();

        await Assert.That(continued.Single()).IsEqualTo("acp_binding_unavailable");
        await Assert.That(f.Factory.LastAcpRuntime!.HasExited).IsTrue();
        await Assert.That(f.Factory.LastAcpRuntime!.ReleaseFirstTurnCalls).IsEqualTo(0);
        await Assert.That(Directory.Exists(entry.Launch.WorktreePath)).IsTrue();
        await Assert.That(f.Orch.ResumeLedger!.TryRead("terminal-1")!.LastError).IsEqualTo("acp_binding_unavailable");
    }

    [Test]
    public async Task A_stop_inside_the_readiness_window_ends_the_agent_without_a_failed_resume() {
        var f = Build(configure: c => c.ResumeReadinessWindow = TimeSpan.FromSeconds(20));
        await using var _ = f.Orch;
        var worktree = Tmp.CreateDir("wt-stopped");
        Directory.CreateDirectory(Path.Combine(worktree, ".git"));
        Entry(f, "stopped-1", worktree: worktree, standalone: true);
        var continued = 0;
        f.Orch.ContinueEntry = (_, _, _) => {
            Interlocked.Increment(ref continued);
            return Task.FromResult(ResumeOutcome.Interrupted);
        };

        f.Orch.LoadResumeLedger();
        var lane = f.Orch.ResumeOnBootAsync(CancellationToken.None);
        await WaitHarness.PollUntilAsync(() => f.Orch.GetAgentForTest("stopped-1") is not null);

        await f.Orch.HandleStopAgent("stopped-1");
        await WaitHarness.WaitBoundedAsync(lane, "the resume lane");
        await WaitHarness.PollUntilAsync(() => f.Orch.GetAgentForTest("stopped-1") is null);

        await Assert.That(continued).IsEqualTo(0);
        await Assert.That(f.Server.ShutdownReports.Any(r => r.Reason.StartsWith("resume_failed", StringComparison.Ordinal))).IsFalse();
        await Assert.That(Directory.Exists(worktree)).IsFalse();
        await Assert.That(f.Orch.ResumeLedger!.TryRead("stopped-1")).IsNull();
    }

    [Test]
    public async Task A_crash_left_entry_claims_with_the_instance_that_wrote_it() {
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "crashed-1", state: ResumeState.Running, predecessor: null, daemonInstanceId: "instance-crashed");

        f.Orch.LoadResumeLedger();

        await Assert.That(f.Orch.ResumingClaims().Single().PredecessorInstanceId).IsEqualTo("instance-crashed");
    }

    [Test]
    public async Task A_failed_private_resume_sends_nothing_for_its_agent() {
        var f = Build(new ResumableFactory { ExitBeforeHandshake = true });
        await using var _ = f.Orch;
        Entry(f, "private-fails-1", isPrivate: true);

        f.Orch.LoadResumeLedger();
        await f.Orch.ResumeOnBootAsync(CancellationToken.None);

        // The native resume, then the continue under a new agent id; both fail.
        await Assert.That(f.Factory.Contexts.Select(c => c.AgentId).Distinct().Count()).IsEqualTo(2);
        await Assert.That(f.Server.LaunchFailedCalls).IsEmpty();
        await Assert.That(f.Server.ShutdownReports).IsEmpty();
        await Assert.That(f.Orch.ResumeLedger!.TryRead("private-fails-1")!.State).IsEqualTo(ResumeState.Interrupted);
    }

    [Test]
    public async Task Worktree_keep_set_lists_candidate_worktrees() {
        var f = Build();
        await using var _ = f.Orch;
        var candidate   = Entry(f, "keep-1");
        var interrupted = Entry(f, "keep-2", state: ResumeState.Interrupted);

        f.Orch.LoadResumeLedger();

        var keep = f.Orch.LedgerWorktreePaths();
        await Assert.That(keep).Contains(candidate.Launch.WorktreePath);
        await Assert.That(keep).Contains(interrupted.Launch.WorktreePath);
    }

    /// <summary>The boot sweep runs before any ledgered agent publishes, so the ledger alone has to keep
    /// the attachment directories a resumed vendor session still refers to, a continuation's predecessor's
    /// included. Vendor resume state is reopened only by the agent itself, so a predecessor's goes.</summary>
    [Test]
    public async Task The_boot_sweep_keeps_ledgered_agents_stores_and_removes_unknown_ones() {
        var f = Build();
        await using var _ = f.Orch;
        Entry(f, "attach-1");
        Entry(f, "attach-2", state: ResumeState.Interrupted);
        Entry(f, "attach-3", inherited: ["attach-0"]);
        var inheritedDir = Directory.CreateDirectory(f.Orch.AttachmentStore.DirectoryFor("attach-0")).FullName;
        var candidate   = Directory.CreateDirectory(f.Orch.AttachmentStore.DirectoryFor("attach-1")).FullName;
        var interrupted = Directory.CreateDirectory(f.Orch.AttachmentStore.DirectoryFor("attach-2")).FullName;
        var unknown     = Directory.CreateDirectory(f.Orch.AttachmentStore.DirectoryFor("unknown-1")).FullName;
        var stateDir    = f.Config.Store.StateDirectory(f.Config.Name);
        var homes       = new[] { "attach-0", "attach-1", "attach-2", "unknown-1" }
            .ToDictionary(id => id, id => AntigravityReviewerHome.CreateAt(stateDir, AntigravityAgentHome.PathFor(stateDir, id), [], false, reuse: false));

        f.Orch.LoadResumeLedger();
        DaemonRunner.SweepOrphanedAgentStores(f.Orch, stateDir, NullLogger.Instance);

        await Assert.That(Directory.Exists(candidate)).IsTrue();
        await Assert.That(Directory.Exists(interrupted)).IsTrue();
        await Assert.That(Directory.Exists(inheritedDir)).IsTrue();
        await Assert.That(Directory.Exists(unknown)).IsFalse();
        await Assert.That(homes.Where(h => Directory.Exists(h.Value)).Select(h => h.Key)).IsEquivalentTo(["attach-1", "attach-2"]);
    }

    [Test]
    public async Task Interrupted_entries_older_than_thirty_days_are_reaped_with_their_ring() {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 17, 12, 0, 0, TimeSpan.Zero));
        var f = Build(time: time);
        await using var _ = f.Orch;
        var stale = Entry(f, "stale-1", state: ResumeState.Interrupted, at: time.GetUtcNow() - TimeSpan.FromDays(31));
        var young = Entry(f, "young-1", state: ResumeState.Interrupted, at: time.GetUtcNow() - TimeSpan.FromDays(29));
        await File.WriteAllBytesAsync(f.Orch.ResumeLedger!.RingPath("stale-1"), "old output"u8.ToArray());

        f.Orch.LoadResumeLedger();

        await Assert.That(f.Orch.ResumeLedger!.TryRead("stale-1")).IsNull();
        await Assert.That(File.Exists(f.Orch.ResumeLedger!.RingPath("stale-1"))).IsFalse();
        await Assert.That(f.Orch.ResumeLedger!.TryRead("young-1")!.State).IsEqualTo(ResumeState.Interrupted);
        await Assert.That(f.Orch.LedgerWorktreePaths()).DoesNotContain(stale.Launch.WorktreePath);
        await Assert.That(f.Orch.LedgerWorktreePaths()).Contains(young.Launch.WorktreePath);
    }
}
