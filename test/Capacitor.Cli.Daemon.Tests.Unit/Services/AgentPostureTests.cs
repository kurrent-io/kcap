using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Core.GroupChats;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Resume;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Services.ContextLog;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// Each hosted agent carries a posture from its launch through every resume; SetAgentPosture changes it live only where
/// the runtime can, and a vendor advertises asks only where its factory enforces read-only.
public class AgentPostureTests {
    [TempHome] public required TempHome Home { get; init; }
    [TempDir]  public required TempDir  Tmp  { get; init; }

    [Test]
    [Arguments("codex-app-server", true,  false)]
    [Arguments("codex-pty",        true,  false)]
    [Arguments("claude",           true,  false)]
    [Arguments("pi",               false, false)]
    public async Task Vendor_tokens_follow_enforcement(string factory, bool askReadOnly, bool live) {
        var tokens = HostedVendorCapabilityMatrix.Build(PostureRig.Available(factory, Home), PostureRig.TestedVersions, contextServerReady: true)!
            .Single().Value;

        await Assert.That(tokens.Contains(HostedVendorCapabilities.AskReadOnly)).IsEqualTo(askReadOnly);
        await Assert.That(tokens.Contains(HostedVendorCapabilities.PostureLive)).IsEqualTo(live);
    }

    /// Posture-live is claimed only beside ask-read-only: a live change to a posture the vendor cannot enforce means nothing.
    [Test]
    [Arguments(false, false, false, false)]
    [Arguments(false, true,  false, false)]
    [Arguments(true,  false, true,  false)]
    [Arguments(true,  true,  true,  true)]
    public async Task A_factory_s_enforcement_decides_its_tokens(bool enforces, bool appliesLive, bool askReadOnly, bool live) {
        var factory = new SpyHostedAgentRuntimeFactory("kiro") {
            ContextClaims = [HostedVendorCapabilities.ReservedServer], PostureEnforcement = new(enforces, appliesLive),
        };
        var tokens = HostedVendorCapabilityMatrix.Build(
            new Dictionary<string, IHostedAgentRuntimeFactory>(StringComparer.Ordinal) { ["kiro"] = factory },
            PostureRig.TestedVersions, contextServerReady: true)!["kiro"];

        await Assert.That(tokens.Contains(HostedVendorCapabilities.AskReadOnly)).IsEqualTo(askReadOnly);
        await Assert.That(tokens.Contains(HostedVendorCapabilities.PostureLive)).IsEqualTo(live);
    }

    [Test]
    public async Task A_posture_the_runtime_cannot_change_live_needs_a_relaunch() {
        await using var rig = await PostureRig.Agent(posture: AgentPostures.ReadOnly, appliesLive: false);

        var r = await rig.Handler.HandleAsync(new(rig.AgentId, AgentPostures.Write, "c1"), default);

        await Assert.That(r.Outcome).IsEqualTo(AgentPostureOutcomes.RelaunchRequired);
        await Assert.That(rig.State.Current).IsEqualTo(AgentPostures.ReadOnly);
    }

    /// A vendor that does not enforce read-only launches the same process at either posture, so a relaunch would only cost
    /// the conversation; the change is recorded and applied.
    [Test]
    [Arguments(AgentPostures.ReadOnly, AgentPostures.Write)]
    [Arguments(AgentPostures.Write, AgentPostures.ReadOnly)]
    public async Task An_unenforced_posture_change_is_applied_without_a_relaunch(string from, string to) {
        await using var rig = await PostureRig.Agent(posture: from, appliesLive: false, enforces: false);

        var r = await rig.Handler.HandleAsync(new(rig.AgentId, to, "c1"), default);

        await Assert.That(r.Outcome).IsEqualTo(AgentPostureOutcomes.Applied);
        await Assert.That(rig.State.Current).IsEqualTo(to);
        await Assert.That(rig.Orch.ResumeLedger!.TryRead(rig.AgentId)!.Launch.Posture).IsEqualTo(to);
    }

    /// Each vendor family's own factory claim decides the handler's answer to a change its runtime cannot make live: the
    /// enforcing ones relaunch, the rest apply and record it.
    [Test]
    [Arguments("claude",           AgentPostureOutcomes.RelaunchRequired, AgentPostures.ReadOnly)]
    [Arguments("codex-app-server", AgentPostureOutcomes.RelaunchRequired, AgentPostures.ReadOnly)]
    [Arguments("codex-pty",        AgentPostureOutcomes.RelaunchRequired, AgentPostures.ReadOnly)]
    [Arguments("pi",               AgentPostureOutcomes.Applied,          AgentPostures.Write)]
    public async Task A_vendor_family_relaunches_only_where_it_enforces(string factory, string expected, string after) {
        var enforcement = PostureRig.Available(factory, Home).Single().Value.PostureEnforcement;
        await using var rig = await PostureRig.Agent(posture: AgentPostures.ReadOnly, appliesLive: false, enforcement);

        var r = await rig.Handler.HandleAsync(new(rig.AgentId, AgentPostures.Write, "c1"), default);

        await Assert.That(r.Outcome).IsEqualTo(expected);
        await Assert.That(rig.State.Current).IsEqualTo(after);
    }

    [Test]
    public async Task Setting_the_current_posture_is_applied() {
        await using var rig = await PostureRig.Agent(posture: AgentPostures.ReadOnly, appliesLive: false);

        var r = await rig.Handler.HandleAsync(new(rig.AgentId, AgentPostures.ReadOnly, "c1"), default);

        await Assert.That(r.Outcome).IsEqualTo(AgentPostureOutcomes.Applied);
        await Assert.That(rig.Runtime.PostureCalls).IsEmpty();
    }

    /// A live change is what a restart resumes with, so the ledger takes it at once.
    [Test]
    public async Task A_live_change_is_applied_and_recorded() {
        await using var rig = await PostureRig.Agent(posture: AgentPostures.ReadOnly, appliesLive: true);

        var r = await rig.Handler.HandleAsync(new(rig.AgentId, AgentPostures.Write, "c1"), default);

        await Assert.That(r.Outcome).IsEqualTo(AgentPostureOutcomes.Applied);
        await Assert.That(rig.State.Current).IsEqualTo(AgentPostures.Write);
        await Assert.That(rig.Runtime.PostureCalls).IsEquivalentTo([AgentPostures.Write]);
        await Assert.That(rig.Orch.ResumeLedger!.TryRead(rig.AgentId)!.Launch.Posture).IsEqualTo(AgentPostures.Write);
    }

    /// A command delivered twice answers what it answered first, even after a later command moved the posture on.
    [Test]
    public async Task A_repeated_command_answers_its_first_outcome() {
        await using var rig = await PostureRig.Agent(posture: AgentPostures.ReadOnly, appliesLive: true);
        await rig.Handler.HandleAsync(new(rig.AgentId, AgentPostures.Write, "c1"), default);
        await rig.Handler.HandleAsync(new(rig.AgentId, AgentPostures.ReadOnly, "c2"), default);

        var again = await rig.Handler.HandleAsync(new(rig.AgentId, AgentPostures.Write, "c1"), default);

        await Assert.That(again.Outcome).IsEqualTo(AgentPostureOutcomes.Applied);
        await Assert.That(rig.State.Current).IsEqualTo(AgentPostures.ReadOnly);
        await Assert.That(rig.Runtime.PostureCalls).IsEquivalentTo([AgentPostures.Write, AgentPostures.ReadOnly]);
    }

    [Test]
    public async Task An_unknown_agent_is_refused() {
        await using var rig = await PostureRig.Agent(posture: null, appliesLive: true);

        var r = await rig.Handler.HandleAsync(new("someone-else", AgentPostures.ReadOnly, "c1"), default);

        await Assert.That(r).IsEqualTo(new AgentPostureResponse(AgentPostureOutcomes.Refused, "unknown_agent"));
    }

    /// An agent in teardown is about to exit, so a turn sent to it would be lost even at its current posture.
    [Test]
    public async Task An_agent_being_torn_down_is_refused() {
        await using var rig = await PostureRig.Agent(posture: AgentPostures.ReadOnly, appliesLive: true);
        Volatile.Write(ref rig.Orch.GetAgentForTest(rig.AgentId)!.CleanupStarted, 1);

        var r = await rig.Handler.HandleAsync(new(rig.AgentId, AgentPostures.ReadOnly, "c1"), default);

        await Assert.That(r).IsEqualTo(new AgentPostureResponse(AgentPostureOutcomes.Refused, SetAgentPostureHandler.AgentEnding));
    }

    /// The server retries under the same command id, so a cached refusal would outlive the condition behind it: here an
    /// agent whose launch had not registered it yet.
    [Test]
    public async Task A_refusal_is_not_replayed_to_a_retry() {
        using var repo   = GitRepo.CreateWithCommit();
        var factory      = new SpyHostedAgentRuntimeFactory("antigravity") { SupportsUnattended = true, AppliesPostureLive = true };
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repo, extraRuntimeFactories: [factory]);
        await orch.Postures.HandleAsync(new(PostureRig.Id, AgentPostures.ReadOnly, "c1"), default);
        await orch.HandleLaunchAgentForTest(PostureRig.Launch(repo, AgentPostures.Write));

        var retry = await orch.Postures.HandleAsync(new(PostureRig.Id, AgentPostures.ReadOnly, "c1"), default);

        await Assert.That(retry.Outcome).IsEqualTo(AgentPostureOutcomes.Applied);
        await Assert.That(orch.GetAgentForTest(PostureRig.Id)!.Posture.Current).IsEqualTo(AgentPostures.ReadOnly);
    }

    [Test]
    public async Task An_unknown_posture_is_refused_and_changes_nothing() {
        await using var rig = await PostureRig.Agent(posture: null, appliesLive: true);

        var r = await rig.Handler.HandleAsync(new(rig.AgentId, "admin", "c1"), default);

        await Assert.That(r).IsEqualTo(new AgentPostureResponse(AgentPostureOutcomes.Refused, "unknown_posture"));
        await Assert.That(rig.State.Current).IsEqualTo(AgentPostures.Write);
        await Assert.That(rig.Runtime.PostureCalls).IsEmpty();
    }

    [Test]
    [Arguments(null, AgentPostures.Write)]
    [Arguments(AgentPostures.ReadOnly, AgentPostures.ReadOnly)]
    public async Task A_launch_starts_its_runtime_and_ledger_at_its_posture(string? sent, string expected) {
        await using var rig = await PostureRig.Agent(posture: sent, appliesLive: false);

        await Assert.That(rig.Factory.LastContext!.Posture).IsEqualTo(expected);
        await Assert.That(rig.State.Current).IsEqualTo(expected);
        await Assert.That(rig.Orch.ResumeLedger!.TryRead(rig.AgentId)!.Launch.Posture).IsEqualTo(expected);
    }

    [Test]
    public async Task A_launch_naming_an_unknown_posture_fails() {
        using var repo   = GitRepo.CreateWithCommit();
        var server       = new CaptureServerConnection();
        var factory      = new SpyHostedAgentRuntimeFactory("antigravity") { SupportsUnattended = true };
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repo, extraRuntimeFactories: [factory]);

        await orch.HandleLaunchAgentForTest(PostureRig.Launch(repo, "admin"));

        await Assert.That(factory.StartCalls).IsEqualTo(0);
        await Assert.That(server.LaunchFailedCalls.Single().Reason).StartsWith("agent_posture_invalid");
    }

    /// A Codex entry carries the sandbox pair the daemon recorded for its read-only posture, which the posture policy must
    /// take back from the daemon's own resume.
    [Test]
    [Arguments("antigravity", null, null)]
    [Arguments("codex", "read-only", "never")]
    public async Task A_resumed_agent_keeps_its_posture(string vendor, string? sandbox, string? approval) {
        var repo    = Tmp.CreateDir("repo");
        var factory = new SpyHostedAgentRuntimeFactory(vendor) { SupportsUnattended = true, ResumesOnRestart = true, EmitsTerminalOutput = true };
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repo, extraRuntimeFactories: [factory],
            configure: c => {
                c.InstanceId            = "instance-now";
                c.ResumeReadinessWindow = TimeSpan.FromMilliseconds(100);
            });
        var stamp    = TimeProvider.System.GetUtcNow();
        var worktree = Tmp.CreateDir("wt");
        var launch = new ResumeLaunchDescriptor(
            Prompt: "build the thing", Model: "auto", Effort: null, RepoPath: repo, WorktreePath: worktree, Work: WorkLocation.OwnedWorktree,
            GitRelativeCwd: null, SandboxPolicy: sandbox, ApprovalPolicy: approval, PermissionPreset: null, McpConfigPath: null,
            Title: "the thing", IsPrivate: false, Origin: "server", RequesterUserId: "user-1", RequesterDisplay: "User One",
            ConsentSource: "default", ConsentAt: stamp.ToString("O"), FlowRunId: null, FlowRole: null,
            WorktreeBranch: "capacitor/custom-r1", WorktreeIsStandalone: false, WorktreeSourceRepo: repo,
            Posture: AgentPostures.ReadOnly);
        orch.ResumeLedger!.Write(new ResumeLedgerEntry(
            ResumeLedgerEntry.CurrentSchemaVersion, "r1", "daemon-1", stamp, stamp, vendor, "pty",
            "session-r1", "vendor-session-1", launch, ResumeState.Resuming, Attempts: 0, LastError: null,
            PredecessorInstanceId: "instance-old", ResumingAt: stamp, DaemonInstanceId: null));

        orch.LoadResumeLedger();
        await orch.ResumeOnBootAsync(CancellationToken.None);

        await Assert.That(factory.StartCalls).IsEqualTo(1);
        await Assert.That(factory.LastContext!.Posture).IsEqualTo(AgentPostures.ReadOnly);
        await Assert.That(orch.GetAgentForTest("r1")!.Posture.Current).IsEqualTo(AgentPostures.ReadOnly);
    }
}
