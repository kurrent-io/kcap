using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>The server's <c>StopAgentKeepingSession</c> stops an agent so the server can relaunch it into the same session:
/// the process goes and the slot is freed, but the daemon sends no <c>EndAgentSession</c>, so the session stays claimable.</summary>
public class AgentOrchestratorStopKeepingSessionTests {
    static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    sealed class ResumableFactory(bool resumes) : IHostedAgentRuntimeFactory {
        public string CliPath => "unused";
        public string Vendor => "cursor";
        public bool SupportsUnattended => false;
        public bool IsAvailable() => true;
        public bool SupportsRestartResume(string? runtimeTransport) => resumes;

        public Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) => throw new NotSupportedException();
    }

    static AgentOrchestrator Build(CaptureServerConnection server, bool resumes = true) => AgentOrchestratorHarness.BuildOrchestrator(
        server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(), extraRuntimeFactories: [new ResumableFactory(resumes)]);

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
