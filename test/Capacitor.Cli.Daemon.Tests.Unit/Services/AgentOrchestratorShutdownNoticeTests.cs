using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>
/// A shutting-down daemon tells the server first, before it stops or keeps any agent, so the server routes it nothing
/// more; and from then on it refuses input and launches with the answers the server already understands.
/// </summary>
public class AgentOrchestratorShutdownNoticeTests {
    [TempDaemonPaths] public required TempDaemonStore Store { get; init; }

    AgentOrchestrator Build(CaptureServerConnection server) => AgentOrchestratorHarness.BuildOrchestrator(
        server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(), configure: c => c.Store = Store.Store);

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task The_notice_goes_out_before_any_agent_is_stopped(bool keepAgents) {
        var runtime = new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: true);
        var stopsAtNotice = -1;
        var server  = new CaptureServerConnection();
        server.OnShutdownNotice = () => stopsAtNotice = runtime.StopCalls.Count;
        var orch = Build(server);
        orch.ShutdownIntent = keepAgents ? ShutdownIntent.KeepAgents : ShutdownIntent.EndAgents;
        AgentOrchestratorHarness.SeedAcpAgent(orch, "agent-1", runtime);

        await orch.DisposeAsync();

        await Assert.That(server.ShutdownNotices.Single()).IsEqualTo(new DaemonShutdownReport("shutdown", keepAgents));
        await Assert.That(stopsAtNotice).IsEqualTo(0);
        await Assert.That(runtime.StopCalls).IsNotEmpty();
    }

    [Test]
    public async Task After_the_notice_input_and_launches_are_refused_with_answers_the_server_knows() {
        var server  = new CaptureServerConnection();
        await using var orch = Build(server);
        var runtime = new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: true);
        AgentOrchestratorHarness.SeedAcpAgent(orch, "agent-1", runtime);
        var dispatch = Guid.NewGuid();

        await orch.AnnounceShutdownAsync();
        await orch.HandleSendInputForTest(new SendInputCommand("agent-1", "hello", null, dispatch));
        await orch.SubmitLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-2", Store.Store.Directory));

        await Assert.That(runtime.UserInputs).IsEmpty();
        await Assert.That(server.InputRejections).IsEquivalentTo([(dispatch, "agent-1", AgentOrchestrator.SendInputDropReason.DaemonShuttingDown)]);
        await Assert.That(server.LaunchFailedCalls.Single().AgentId).IsEqualTo("agent-2");
        await Assert.That(server.LaunchFailedCalls.Single().Reason).StartsWith("daemon_shutting_down");
    }
}
