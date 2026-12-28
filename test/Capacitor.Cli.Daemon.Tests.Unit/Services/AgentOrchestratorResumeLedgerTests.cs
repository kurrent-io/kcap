using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Resume;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>
/// The orchestrator keeps one resume-ledger entry per interactive agent for as long as the agent
/// lives, so a successor daemon has a launch to resume; a normal end removes it.
/// </summary>
public class AgentOrchestratorResumeLedgerTests {
    sealed class ObservingAcpFactory(string vendor = "cursor") : IHostedAgentRuntimeFactory {
        readonly SpyAcpHostedAgentRuntimeFactory _inner = new(vendor);
        public string CliPath => _inner.CliPath;
        public string Vendor => _inner.Vendor;
        public bool SupportsUnattended => false;
        public Func<ResumeLedgerEntry?>? Observe { get; set; }
        public ResumeLedgerEntry? ObservedAtStart { get; private set; }
        public bool IsAvailable() => true;

        public Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) {
            ObservedAtStart = Observe?.Invoke();
            return _inner.StartAsync(ctx, ct);
        }
    }

    sealed class ObservingThenFailingFactory : IHostedAgentRuntimeFactory {
        public string CliPath => "x";
        public string Vendor => "cursor";
        public bool SupportsUnattended => false;
        public Func<ResumeLedgerEntry?>? Observe { get; set; }
        public ResumeLedgerEntry? ObservedAtStart { get; private set; }
        public bool IsAvailable() => true;

        public Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) {
            ObservedAtStart = Observe?.Invoke();
            throw new InvalidOperationException("boom");
        }
    }

    [Test]
    public async Task Admitted_launch_writes_a_running_ledger_entry_before_the_runtime_starts() {
        using var repoPath = GitRepo.CreateWithCommit();
        var factory = new ObservingAcpFactory();
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory], configure: c => c.InstanceId = "instance-now");
        factory.Observe = () => orch.ResumeLedger!.TryRead("ledger-launch");

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("ledger-launch", repoPath));

        var atStart = factory.ObservedAtStart;
        await Assert.That(atStart).IsNotNull();
        await Assert.That(atStart!.State).IsEqualTo(ResumeState.Running);
        await Assert.That(atStart.Vendor).IsEqualTo("cursor");
        await Assert.That(atStart.Launch.Origin).IsEqualTo("server");
        await Assert.That(atStart.Launch.ConsentSource).IsEqualTo("default");
        await Assert.That(atStart.Launch.ConsentAt).IsNotNull();
        await Assert.That(atStart.Launch.Prompt).IsEqualTo("do work");
        await Assert.That(atStart.Launch.RepoPath).IsEqualTo((string)repoPath);

        var agent = orch.GetAgentForTest("ledger-launch")!;
        await Assert.That(atStart.Launch.WorktreePath).IsEqualTo(agent.Worktree.Path);
        await Assert.That(atStart.Launch.WorktreeBranch).IsEqualTo(agent.Worktree.Branch);
        await Assert.That(atStart.Launch.WorktreeIsStandalone).IsEqualTo(agent.Worktree.IsStandalone);
        await Assert.That(atStart.Launch.WorktreeSourceRepo).IsEqualTo(agent.Worktree.SourceRepo);
        await Assert.That(atStart.DaemonInstanceId).IsEqualTo("instance-now");
        var after = orch.ResumeLedger!.TryRead("ledger-launch")!;
        await Assert.That(after.SessionId).IsEqualTo(agent.SessionId);
        await Assert.That(after.SessionId).IsNotNull();
        await Assert.That(after.Transport).IsEqualTo(agent.RuntimeTransport);
        await Assert.That(after.HasTerminal).IsEqualTo(agent.Runtime.EmitsTerminalOutput);
        await Assert.That(after.TranscriptFormat).IsEqualTo(AgentOrchestrator.TranscriptFormatOf(agent));
        await Assert.That(after.StartedAt?.UtcDateTime).IsEqualTo(agent.CreatedAt);
        await Assert.That(after.Launch.ConsentSource).IsEqualTo("default");
        await Assert.That(after.Launch.ConsentAt).IsEqualTo(atStart.Launch.ConsentAt);
        await Assert.That(after.CreatedAt).IsEqualTo(atStart.CreatedAt);
        await Assert.That(after.Launch.WorktreeBranch).IsEqualTo(agent.Worktree.Branch);
        await Assert.That(after.DaemonInstanceId).IsEqualTo("instance-now");
    }

    /// <summary>A resume relaunches with the launch's permission mode, so the pre-start entry and its
    /// rewrite both carry it.</summary>
    [Test]
    public async Task Both_ledger_writes_record_the_claude_permission_mode() {
        using var repoPath = GitRepo.CreateWithCommit();
        var factory = new ObservingAcpFactory("claude");
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);
        factory.Observe = () => orch.ResumeLedger!.TryRead("ledger-mode");

        await orch.HandleLaunchAgentForTest(
            AgentOrchestratorHarness.NewCursorLaunch("ledger-mode", repoPath) with { Vendor = "claude", PermissionMode = "acceptEdits" });

        await Assert.That(orch.GetAgentForTest("ledger-mode")).IsNotNull();
        await Assert.That(factory.ObservedAtStart!.Launch.PermissionMode).IsEqualTo("acceptEdits");
        await Assert.That(orch.ResumeLedger!.TryRead("ledger-mode")!.Launch.PermissionMode).IsEqualTo("acceptEdits");
    }

    [Test]
    [Arguments(null, true)]
    [Arguments("Named by the caller", false)]
    public async Task Both_ledger_writes_record_whether_the_start_title_was_cut_from_the_prompt(string? title, bool derived) {
        using var repoPath = GitRepo.CreateWithCommit();
        var factory = new ObservingAcpFactory();
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);
        factory.Observe = () => orch.ResumeLedger!.TryRead("ledger-title");

        await orch.HandleLaunchAgentForTest(
            AgentOrchestratorHarness.NewCursorLaunch("ledger-title", repoPath) with { Title = title });

        await Assert.That(orch.GetAgentForTest("ledger-title")).IsNotNull();
        await Assert.That(factory.ObservedAtStart!.Launch.TitleDerived).IsEqualTo(derived);
        await Assert.That(orch.ResumeLedger!.TryRead("ledger-title")!.Launch.TitleDerived).IsEqualTo(derived);
    }

    [Test]
    public async Task A_launch_that_fails_to_start_leaves_no_entry() {
        using var repoPath = GitRepo.CreateWithCommit();
        var factory = new ObservingThenFailingFactory();
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);
        factory.Observe = () => orch.ResumeLedger!.TryRead("ledger-fail");

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("ledger-fail", repoPath));

        await Assert.That(factory.ObservedAtStart).IsNotNull();
        await Assert.That(orch.ResumeLedger!.TryRead("ledger-fail")).IsNull();
    }

    [Test]
    public async Task Learning_the_session_id_rewrites_the_entry() {
        await using var orch = Build();
        var agent = orch.SeedAgentForTest("ledger-session");
        orch.WriteLedger(agent, cmd: null, origin: "local", consent: null);

        await orch.RunDiscoveryForTest(agent, _ => ("0123456789abcdef0123456789abcdef", "/t.jsonl"));

        var entry = orch.ResumeLedger!.TryRead("ledger-session");
        await Assert.That(entry).IsNotNull();
        await Assert.That(entry!.SessionId).IsEqualTo("0123456789abcdef0123456789abcdef");
        await Assert.That(entry.VendorSession).IsEqualTo("0123456789abcdef0123456789abcdef");
    }

    [Test]
    public async Task Normal_end_deletes_the_entry() {
        await using var orch = Build();
        var agent = orch.SeedAgentForTest("ledger-end");
        orch.WriteLedger(agent, cmd: null, origin: "local", consent: null);
        await Assert.That(orch.ResumeLedger!.TryRead("ledger-end")).IsNotNull();

        await orch.CleanupAgentForTest("ledger-end");

        await Assert.That(orch.ResumeLedger!.TryRead("ledger-end")).IsNull();
    }

    [Test]
    public async Task A_pending_resume_keeps_the_entry_and_the_pid_record() {
        var launchers = AgentOrchestratorHarness.Launcher("codex");
        var launcher  = (SpyHostedAgentLauncher)launchers["codex"];
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), launchers);
        using var tmp = new TempDir();
        var worktree  = tmp.CreateDir("worktree");
        var mcpConfig = tmp.CreateFile("mcp.json", "{}");
        var agent = orch.SeedAgentForTest("ledger-pending", worktree: new WorktreeInfo(worktree, "b", "/repo"));
        agent.McpConfigPath = mcpConfig;
        orch.WriteLedger(agent, cmd: null, origin: "local", consent: null);
        orch.WritePidRecordForTest(new AgentPidRecord(
            "ledger-pending", 999_999, "identity", PidIdentityKind.Present, "Default", "codex", null, null,
            orch.DaemonIdForTest, orch.DaemonEpochForTest, TimeProvider.System.GetUtcNow()));
        agent.ResumePending = true;

        await orch.CleanupAgentForTest("ledger-pending");

        await Assert.That(orch.ResumeLedger!.TryRead("ledger-pending")).IsNotNull();
        await Assert.That(orch.PidRecordsForTest().Any(r => r.AgentId == "ledger-pending")).IsTrue();
        await Assert.That(Directory.Exists(worktree)).IsTrue();
        await Assert.That(File.Exists(mcpConfig)).IsTrue();
        await Assert.That(launcher.CleanupCalls).IsEqualTo(0);
    }

    /// The directory is left read-only, so the write fails with an access error rather than an
    /// IOException; the launch must still complete.
    [Test]
    public async Task An_unwritable_ledger_does_not_fail_the_launch() {
        if (OperatingSystem.IsWindows()) return;

        using var repoPath = GitRepo.CreateWithCommit();
        var logger = new CapturingLogger<AgentOrchestrator>();
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [new ObservingAcpFactory()], logger: logger);
        var resumeDir = Path.GetDirectoryName(orch.ResumeLedger!.EntryPath("ledger-denied"))!;
        Directory.CreateDirectory(resumeDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        try {
            await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("ledger-denied", repoPath));

            await Assert.That(orch.GetAgentForTest("ledger-denied")).IsNotNull();
            await Assert.That(orch.ResumeLedger!.TryRead("ledger-denied")).IsNull();
            await Assert.That(logger.Entries.Any(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
                                                   && e.Message.Contains("Resume ledger")
                                                   && e.Message.Contains("ledger-denied"))).IsTrue();
        } finally {
            File.SetUnixFileMode(resumeDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// An ACP agent has its session at launch, so no later discovery fills the id in.
    [Test]
    public async Task An_acp_launch_writes_its_kcap_id_with_the_entry() {
        using var repoPath = GitRepo.CreateWithCommit();
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [new ObservingAcpFactory()]);

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("ledger-acp", repoPath) with {
            KcapSessionId = "0193a8c4-5e1d-7c2a-9b3f-4d6e8a1c2b3d" });

        await Assert.That(orch.ResumeLedger!.TryRead("ledger-acp")!.KcapSessionId).IsEqualTo("0193a8c4-5e1d-7c2a-9b3f-4d6e8a1c2b3d");
    }

    /// A daemon that stops while the runtime starts resumes from the pre-start entry, so the id is already in it.
    [Test]
    public async Task The_pre_start_entry_carries_the_kcap_id() {
        using var repoPath = GitRepo.CreateWithCommit();
        var factory = new ObservingAcpFactory();
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);
        factory.Observe = () => orch.ResumeLedger!.TryRead("ledger-pre-start");

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("ledger-pre-start", repoPath) with {
            KcapSessionId = "0193a8c4-5e1d-7c2a-9b3f-4d6e8a1c2b3d" });

        await Assert.That(factory.ObservedAtStart!.KcapSessionId).IsEqualTo("0193a8c4-5e1d-7c2a-9b3f-4d6e8a1c2b3d");
    }

    [Test]
    public async Task A_found_session_writes_its_kcap_id_to_the_entry() {
        await using var orch = Build();
        var agent = orch.SeedAgentForTest("ledger-kcap", kcapSessionId: "0193a8c4-5e1d-7c2a-9b3f-4d6e8a1c2b3d");

        orch.WriteLedger(agent, cmd: null, origin: "server", consent: null);
        agent.SessionId = "sess";
        orch.UpdateLedgerSession(agent);

        await Assert.That(orch.ResumeLedger!.TryRead("ledger-kcap")!.KcapSessionId).IsEqualTo("0193a8c4-5e1d-7c2a-9b3f-4d6e8a1c2b3d");
    }

    [Test]
    public async Task A_flow_participant_writes_no_entry() {
        await using var orch = Build();
        var agent = orch.SeedAgentForTest("ledger-flow", LaunchKind.ReviewFlow, flowRunId: "run-1", flowRole: "reviewer");

        orch.WriteLedger(agent, cmd: null, origin: "server", consent: null);
        agent.SessionId = "sess";
        orch.UpdateLedgerSession(agent);

        await Assert.That(orch.ResumeLedger!.ReadAll()).IsEmpty();
    }

    [Test]
    public async Task A_local_spawn_writes_a_local_entry_without_consent() {
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new FixedPtyProcessFactory(new OneChunkThenBlockPtyProcess()),
            AgentOrchestratorHarness.Launcher("claude"));
        using var cwd = new TempDir();

        var readBuf = new MemoryStream();
        await FrameCodec.WriteAsync(readBuf, LocalFrame.Detach(), default);
        readBuf.Position = 0;
        await using var client = new DuplexTestStream(readBuf, new MemoryStream());
        await orch.HandleLocalSpawnAsync(
            FrameCodec.Spawn("claude", WorkLocation.BorrowedCwd, isPrivate: true, cwd.Path, [], 80, 24), client, default);

        var entry = orch.ResumeLedger!.ReadAll().Single();
        await Assert.That(entry.Launch.Origin).IsEqualTo("local");
        await Assert.That(entry.Launch.ConsentSource).IsNull();
        await Assert.That(entry.Launch.Work).IsEqualTo(WorkLocation.BorrowedCwd);
        await Assert.That(entry.Launch.IsPrivate).IsTrue();
    }

    /// A recovery relaunches from the entry, not from the user's args: an unrecorded mode would leave the
    /// resumed Claude on whatever <c>permissions.defaultMode</c> it inherits.
    [Test]
    public async Task A_local_spawn_records_the_permission_mode_its_args_select() {
        var launchers = new Dictionary<string, IHostedAgentLauncher> {
            ["claude"] = new SpyHostedAgentLauncher("claude", cliPath: "spy-claude") { PassthroughPermissionMode = "manual" }
        };
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new FixedPtyProcessFactory(new OneChunkThenBlockPtyProcess()), launchers);
        using var cwd = new TempDir();

        var readBuf = new MemoryStream();
        await FrameCodec.WriteAsync(readBuf, LocalFrame.Detach(), default);
        readBuf.Position = 0;
        await using var client = new DuplexTestStream(readBuf, new MemoryStream());
        await orch.HandleLocalSpawnAsync(
            FrameCodec.Spawn("claude", WorkLocation.BorrowedCwd, isPrivate: true, cwd.Path, [], 80, 24), client, default);

        await Assert.That(orch.ResumeLedger!.ReadAll().Single().Launch.PermissionMode).IsEqualTo("manual");
    }

    [Test]
    public async Task A_claude_launch_keeps_its_unconfirmed_pin_only_as_the_vendor_session() {
        using var repoPath = GitRepo.CreateWithCommit();
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), AgentOrchestratorHarness.Launcher("claude"),
            allowedRepoPath: repoPath);

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("pin-launch", repoPath) with { Vendor = "claude" });

        var agent = orch.GetAgentForTest("pin-launch")!;
        var entry = orch.ResumeLedger!.TryRead("pin-launch")!;
        await Assert.That(Guid.TryParse(entry.VendorSession, out _)).IsTrue();
        await Assert.That(entry.SessionId).IsNull();
        await Assert.That(agent.VendorSession).IsEqualTo(entry.VendorSession);
        await Assert.That(agent.SessionId).IsNull();
    }

    /// <summary>A killed daemon writes nothing at its stop, so the entry has to follow the agent's waiting state
    /// as it changes, or its successor reads every killed agent as cut off mid-turn and starts a turn for it.</summary>
    [Test]
    public async Task Waiting_edges_write_the_agents_state_to_its_entry() {
        await using var orch = Build();
        var agent = orch.SeedAgentForTest("ledger-waiting");
        orch.WriteLedger(agent, cmd: null, origin: "local", consent: null);
        orch.SetResolvedTitle(agent, "Named since launch");

        agent.ActivityClock.SetAwaitingInput(true);
        var idle = await EntryOnceAsync(orch, "ledger-waiting", e => e.AwaitingInput == true);

        agent.ActivityClock.SetAwaitingInput(false);
        var busy = await EntryOnceAsync(orch, "ledger-waiting", e => e.AwaitingInput == false);

        await Assert.That(idle.AwaitingInput).IsTrue();
        await Assert.That(idle.Launch.Title).IsEqualTo("Named since launch");
        await Assert.That(busy.AwaitingInput).IsFalse();
        await Assert.That(busy.State).IsEqualTo(ResumeState.Running);
    }

    /// <summary>The watcher's idle timeout ends a Codex session while its process lives, and the fence stamps that end
    /// on the entry as soft. A turn afterwards means the session ran on, so the stamp must go, or the next restart leaves
    /// the agent behind.</summary>
    [Test]
    public async Task A_turn_after_a_soft_end_clears_the_end() {
        await using var orch  = Build();
        var             agent = await SeedWaitingAsync(orch, "ledger-reopened");
        StampEnd(orch, "ledger-reopened", soft: true);

        agent.ActivityClock.SetAwaitingInput(false);
        var reopened = await EntryOnceAsync(orch, "ledger-reopened", e => e.EndCommittedAt is null);

        await Assert.That(reopened.EndCommittedAt).IsNull();
        await Assert.That(reopened.EndCommittedEpoch).IsNull();
        await Assert.That(reopened.EndCommittedSession).IsNull();
        await Assert.That(reopened.EndCommittedSoft).IsNull();
    }

    /// <summary>A turn that starts and ends before the write runs leaves the clock waiting again, yet the session ran on:
    /// the clock keeps the turn's start, so the write, which runs with the clock waiting, still clears the soft end.</summary>
    [Test]
    public async Task A_turn_that_ends_before_the_write_still_clears_a_soft_end() {
        await using var orch  = Build();
        var             agent = await SeedWaitingAsync(orch, "ledger-fast-turn");
        StampEnd(orch, "ledger-fast-turn", soft: true);
        HoldWrites(agent);

        agent.ActivityClock.SetAwaitingInput(false);
        agent.ActivityClock.SetAwaitingInput(true);
        orch.PersistWaiting(agent);

        await Assert.That(agent.ActivityClock.NothingInFlight).IsTrue();
        await Assert.That(orch.ResumeLedger!.TryRead("ledger-fast-turn")!.EndCommittedAt).IsNull();
    }

    /// <summary>A key that clears the terminal's wait is no turn: no prompt reached the agent, so the session did not
    /// outlive its idle end.</summary>
    [Test]
    public async Task A_cleared_terminal_wait_does_not_clear_a_soft_end() {
        await using var orch      = Build();
        var             agent     = await SeedWaitingAsync(orch, "ledger-enter");
        var             committed = StampEnd(orch, "ledger-enter", soft: true);

        agent.ActivityClock.ClearAwaitingInputSince(agent.ActivityClock.WaitGeneration);
        await EntryOnceAsync(orch, "ledger-enter", e => e.AwaitingInput == false);
        await WritesDrainedAsync(agent);

        await Assert.That(agent.ActivityClock.LastTurnStartedUtcTicks).IsEqualTo(0L);
        await Assert.That(orch.ResumeLedger!.TryRead("ledger-enter")!.EndCommittedAt).IsEqualTo(committed);
    }

    /// <summary>A real end, such as a Claude SessionEnd, may be on its way to the server: no turn clears it.</summary>
    [Test]
    public async Task A_turn_never_clears_a_real_end() {
        await using var orch      = Build();
        var             agent     = await SeedWaitingAsync(orch, "ledger-real-end");
        var             committed = StampEnd(orch, "ledger-real-end", soft: false);

        agent.ActivityClock.SetAwaitingInput(false);
        await EntryOnceAsync(orch, "ledger-real-end", e => e.AwaitingInput == false);
        await WritesDrainedAsync(agent);

        await Assert.That(orch.ResumeLedger!.TryRead("ledger-real-end")!.EndCommittedAt).IsEqualTo(committed);
    }

    /// <summary>A soft end committed after the agent's latest turn started is not outlived by it: a write the turn's end
    /// queues keeps it.</summary>
    [Test]
    public async Task A_soft_end_committed_after_the_turn_started_stays() {
        await using var orch  = Build();
        var             agent = await SeedWaitingAsync(orch, "ledger-later-end");
        agent.ActivityClock.SetAwaitingInput(false);
        await EntryOnceAsync(orch, "ledger-later-end", e => e.AwaitingInput == false);
        await WritesDrainedAsync(agent);
        var turnStarted = agent.ActivityClock.LastTurnStartedUtcTicks;
        var committed   = StampEnd(orch, "ledger-later-end", soft: true, at: TimeProvider.System.GetUtcNow().AddMinutes(1));

        agent.ActivityClock.SetAwaitingInput(true);
        var settled = await EntryOnceAsync(orch, "ledger-later-end", e => e.AwaitingInput == true);

        await Assert.That(turnStarted).IsGreaterThan(0L);
        await Assert.That(turnStarted).IsLessThan(committed.UtcTicks);
        await Assert.That(settled.EndCommittedAt).IsEqualTo(committed);
    }

    /// <summary>Keeps the edges from starting a writer of their own, so a test runs the write itself at the moment it
    /// chooses: a writer starts only on the edge that raises the count from zero.</summary>
    static void HoldWrites(AgentInstance agent) => Interlocked.Add(ref agent.UnpersistedWaitEdges, 1_000);

    static async Task<AgentInstance> SeedWaitingAsync(AgentOrchestrator orch, string agentId) {
        var agent = orch.SeedAgentForTest(agentId);
        orch.WriteLedger(agent, cmd: null, origin: "local", consent: null);
        agent.ActivityClock.SetAwaitingInput(true);
        await EntryOnceAsync(orch, agentId, e => e.AwaitingInput == true);
        await WritesDrainedAsync(agent);

        return agent;
    }

    /// <summary>Stamps an end on the entry as the fence would, a minute ago unless told otherwise.</summary>
    static DateTimeOffset StampEnd(AgentOrchestrator orch, string agentId, bool soft, DateTimeOffset? at = null) {
        var committed = at ?? TimeProvider.System.GetUtcNow().AddMinutes(-1);
        var entry     = orch.ResumeLedger!.TryRead(agentId)!;
        orch.ResumeLedger.Write(entry with {
            EndCommittedAt = committed, EndCommittedEpoch = "epoch-1", EndCommittedSession = entry.SessionId, EndCommittedSoft = soft ? true : null
        });

        return committed;
    }

    /// <summary>The written value is read when the write runs, so a quick run of edges ends on the latest one.</summary>
    [Test]
    public async Task A_burst_of_waiting_edges_settles_on_the_last() {
        await using var orch = Build();
        var agent = orch.SeedAgentForTest("ledger-burst");
        orch.WriteLedger(agent, cmd: null, origin: "local", consent: null);

        for (var i = 0; i < 50; i++) agent.ActivityClock.SetAwaitingInput(i % 2 == 0);
        agent.ActivityClock.SetAwaitingInput(true);

        var entry = await EntryOnceAsync(orch, "ledger-burst", e => e.AwaitingInput == true);
        await Task.Delay(TimeSpan.FromMilliseconds(200));

        await Assert.That(entry.AwaitingInput).IsTrue();
        await Assert.That(orch.ResumeLedger!.TryRead("ledger-burst")!.AwaitingInput).IsTrue();
    }

    /// <summary>A background subagent keeps an agent that ended its turn in flight, so its reports move the entry
    /// without any waiting edge: a stop settles it, and a subagent first reported after the turn ended unsettles it.</summary>
    [Test]
    public async Task Subagent_reports_write_the_agents_state_to_its_entry() {
        await using var orch  = Build();
        var             agent = orch.SeedAgentForTest("ledger-subagent");
        var             relay = orch.PermissionBridgeForTest.SubagentHandler!;
        orch.WriteLedger(agent, cmd: null, origin: "local", consent: null);
        static long Now() => TimeProvider.System.GetUtcNow().ToUnixTimeMilliseconds();

        relay(agent.Id, "child-a", true, Now());
        agent.ActivityClock.SetAwaitingInput(true);
        // The edge's own write must land first, or it would read the settled state and prove nothing.
        await WritesDrainedAsync(agent);
        await Assert.That(orch.ResumeLedger!.TryRead("ledger-subagent")!.AwaitingInput).IsNotEqualTo(true);

        relay(agent.Id, "child-a", false, Now() + 1);
        var settled = await EntryOnceAsync(orch, "ledger-subagent", e => e.AwaitingInput == true);
        await WritesDrainedAsync(agent);

        relay(agent.Id, "child-b", true, Now());
        var unsettled = await EntryOnceAsync(orch, "ledger-subagent", e => e.AwaitingInput == false);

        await Assert.That(settled.AwaitingInput).IsTrue();
        await Assert.That(unsettled.AwaitingInput).IsFalse();
        await Assert.That(agent.ActivityClock.AwaitingInput).IsTrue();
    }

    static async Task WritesDrainedAsync(AgentInstance agent) {
        var started = TimeProvider.System.GetTimestamp();

        while (Volatile.Read(ref agent.UnpersistedWaitEdges) > 0 && TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromSeconds(10))
            await Task.Delay(TimeSpan.FromMilliseconds(10));
    }

    static async Task<ResumeLedgerEntry> EntryOnceAsync(AgentOrchestrator orch, string agentId, Func<ResumeLedgerEntry, bool> done) {
        var started = TimeProvider.System.GetTimestamp();

        while (true) {
            var entry = orch.ResumeLedger!.TryRead(agentId)!;
            if (done(entry) || TimeProvider.System.GetElapsedTime(started) > TimeSpan.FromSeconds(10)) return entry;

            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    static AgentOrchestrator Build() => AgentOrchestratorHarness.BuildOrchestrator(
        new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>());
}
