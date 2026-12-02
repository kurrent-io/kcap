using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Resume;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>The server's <c>StopAgentKeepingSession</c> stops an agent so the server can relaunch it into the same session:
/// the process goes and the slot is freed, but the daemon sends no <c>EndAgentSession</c>, so the session stays claimable.</summary>
public class AgentOrchestratorStopKeepingSessionTests {
    static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    [TempDaemonPaths] public required TempDaemonStore Store { get; init; }

    sealed class ResumableFactory(bool resumes) : IHostedAgentRuntimeFactory {
        public string CliPath => "unused";
        public string Vendor => "cursor";
        public bool SupportsUnattended => false;
        public bool IsAvailable() => true;
        public bool SupportsRestartResume(string? runtimeTransport) => resumes;

        public Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) => throw new NotSupportedException();
    }

    AgentOrchestrator Build(CaptureServerConnection server, bool resumes = true) => AgentOrchestratorHarness.BuildOrchestrator(
        server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(), extraRuntimeFactories: [new ResumableFactory(resumes)],
        configure: c => c.Store = Store.Store);

    static Task Keep(AgentOrchestrator orch, string id) =>
        orch.HandleStopAgentKeepingSessionForTest(new StopAgentKeepingSessionCommand(id)).WaitAsync(HangGuard);

    static AgentInstance Seed(AgentOrchestrator orch, string id, FakeHostedAgentRuntime? runtime = null) =>
        AgentOrchestratorHarness.SeedAcpAgent(orch, id, runtime ?? new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: false));

    [Test]
    public async Task The_agent_stops_and_its_slot_is_freed_without_its_session_ending() {
        var server = new CaptureServerConnection();
        await using var orch = Build(server);
        var runtime = new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: false);
        var agent = Seed(orch, "keep", runtime);

        await orch.HandleStopAgentKeepingSessionForTest(new StopAgentKeepingSessionCommand("keep")).WaitAsync(HangGuard);
        await orch.FinalizeAgentRunForTest(agent).WaitAsync(HangGuard);

        await Assert.That(runtime.StopCalls).Contains("terminate");
        await Assert.That(server.StatusChangedCalls).Contains(("keep", "Completed"));
        await Assert.That(server.EndSessionReasons).IsEmpty();
        await Assert.That(orch.GetAgentForTest("keep")).IsNull();
        await Assert.That(server.AgentUnregisteredCalls).Contains("keep");
        await Assert.That(server.AgentUnregisteredStopReasons["keep"]).IsEqualTo(AgentOrchestrator.KeptSessionStopDetail);
    }

    /// <summary>A session its vendor cannot reopen would otherwise stay active with nothing to resume it.</summary>
    [Test]
    public async Task A_vendor_that_cannot_resume_ends_its_session_like_any_stop() {
        var server = new CaptureServerConnection();
        await using var orch = Build(server, resumes: false);
        var agent = Seed(orch, "plain");

        await orch.HandleStopAgentKeepingSessionForTest(new StopAgentKeepingSessionCommand("plain")).WaitAsync(HangGuard);
        await orch.FinalizeAgentRunForTest(agent).WaitAsync(HangGuard);

        await Assert.That(server.EndSessionReasons).IsEquivalentTo(["agent_stopped"]);
        await Assert.That(server.AgentUnregisteredStopReasons["plain"]).IsEqualTo("agent_stopped");
    }

    /// <summary>A real stop after a keep ends the session, whether the kept agent is still on its way down or long gone.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_plain_stop_after_a_keep_ends_the_session(bool finalizedFirst) {
        var server = new CaptureServerConnection();
        await using var orch = Build(server);
        var agent = Seed(orch, "kept");

        await Keep(orch, "kept");
        if (finalizedFirst) await orch.FinalizeAgentRunForTest(agent).WaitAsync(HangGuard);
        await orch.HandleServerStopAgentForTest("kept").WaitAsync(HangGuard);
        if (!finalizedFirst) await orch.FinalizeAgentRunForTest(agent).WaitAsync(HangGuard);
        await Until(() => server.EndSessionReasons.Count > 0);

        await Assert.That(server.EndSessionReasons).IsEquivalentTo(["agent_stopped"]);
    }

    /// <summary>An agent that ended on its own before the keep landed has ended its session once, and the keep adds nothing.</summary>
    [Test]
    public async Task A_keep_after_the_agent_ended_on_its_own_changes_nothing() {
        var server = new CaptureServerConnection();
        await using var orch = Build(server);
        var agent = Seed(orch, "exited");

        await orch.FinalizeAgentRunForTest(agent).WaitAsync(HangGuard);
        await Keep(orch, "exited");

        await Assert.That(server.EndSessionReasons).IsEquivalentTo(["agent_exited"]);
    }

    /// <summary>The server relaunches a kept agent itself, so the next daemon must not resume it as well.</summary>
    [Test]
    public async Task A_shutdown_during_a_keep_leaves_nothing_for_the_next_daemon_to_resume() {
        var orch = Build(new CaptureServerConnection());
        var agent = Seed(orch, "keeping", new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: false) { NeverExitsOnItsOwn = true });
        orch.WriteLedger(agent, cmd: null, origin: "server", consent: null);
        orch.GracefulExitWait = TimeSpan.FromSeconds(30);
        await Assert.That(ResumeLedgerStore.For(Store.Store, "test").TryRead("keeping")).IsNotNull();

        var keep = orch.HandleStopAgentKeepingSessionForTest(new StopAgentKeepingSessionCommand("keeping"));
        await Until(() => agent.StopRequested);
        await orch.DisposeAsync();
        await keep.WaitAsync(HangGuard);

        await Assert.That(ResumeLedgerStore.For(Store.Store, "test").TryRead("keeping")).IsNull();
    }

    /// <summary>A shutdown's resume mark landing while the keep is still on its way to stopping the agent, or a daemon killed
    /// mid-keep, would have the next daemon resume the agent beside the server's relaunch.</summary>
    [Test]
    public async Task A_kept_agent_is_never_marked_for_the_next_daemon_to_resume() {
        await using var orch = Build(new CaptureServerConnection());
        var agent = Seed(orch, "keeping", new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: false) { NeverExitsOnItsOwn = true });
        orch.WriteLedger(agent, cmd: null, origin: "server", consent: null);
        orch.GracefulExitWait  = TimeSpan.FromSeconds(2);
        orch.ShutdownStopGrace = TimeSpan.FromMilliseconds(100);

        var keep = orch.HandleStopAgentKeepingSessionForTest(new StopAgentKeepingSessionCommand("keeping"));
        await Until(() => agent.StopRequested);
        await Assert.That(ResumeLedgerStore.For(Store.Store, "test").TryRead("keeping")).IsNull();

        await orch.PrepareForResumeAsync(agent, CancellationToken.None).WaitAsync(HangGuard);
        await keep.WaitAsync(HangGuard);

        await Assert.That(ResumeLedgerStore.For(Store.Store, "test").TryRead("keeping")).IsNull();
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    public async Task A_command_without_an_agent_id_is_ignored(string? agentId) {
        var server = new CaptureServerConnection();
        await using var orch = Build(server);
        var runtime = new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: false);
        Seed(orch, "bystander", runtime);

        await Keep(orch, agentId!);

        await Assert.That(runtime.StopCalls).IsEmpty();
    }

    static async Task Until(Func<bool> condition) {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        if (!condition()) throw new TimeoutException("condition never held");
    }

    /// <summary>An end another stop or reap already decided is never turned into a keep.</summary>
    [Test]
    public async Task An_end_already_decided_is_kept() {
        var server = new CaptureServerConnection();
        await using var orch = Build(server);
        var agent = Seed(orch, "reaped");
        agent.PendingEndReason = "reviewer_ttl_expired";

        await orch.HandleStopAgentKeepingSessionForTest(new StopAgentKeepingSessionCommand("reaped")).WaitAsync(HangGuard);
        await orch.FinalizeAgentRunForTest(agent).WaitAsync(HangGuard);

        await Assert.That(server.EndSessionReasons).IsEquivalentTo(["reviewer_ttl_expired"]);
    }

    [Test]
    public async Task A_private_agent_is_never_the_servers_to_stop() {
        var server = new CaptureServerConnection();
        await using var orch = Build(server);
        var runtime = new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: false);
        AgentOrchestratorHarness.SeedAcpAgent(orch, "private", runtime, isPrivate: true);

        await orch.HandleStopAgentKeepingSessionForTest(new StopAgentKeepingSessionCommand("private")).WaitAsync(HangGuard);

        await Assert.That(runtime.StopCalls).IsEmpty();
        await Assert.That(orch.GetAgentForTest("private")).IsNotNull();
    }

    [Test]
    public async Task The_daemon_claims_the_capability_once_it_handles_the_stop() {
        var server = new CaptureServerConnection();
        await Assert.That(server.AdvertisedCapabilities ?? []).DoesNotContain(DaemonCapabilities.StopKeepingSession);

        await using var orch = Build(server);

        await Assert.That(server.AdvertisedCapabilities ?? []).Contains(DaemonCapabilities.StopKeepingSession);
    }
}
