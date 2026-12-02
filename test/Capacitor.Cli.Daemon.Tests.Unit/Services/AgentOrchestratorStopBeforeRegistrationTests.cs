using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>
/// A stop of an agent the server has not yet registered kills it at once: it has no session for a graceful exit to
/// save, and the graceful window would hold the execution lane every launch and stop shares.
/// </summary>
public class AgentOrchestratorStopBeforeRegistrationTests {
    [Test]
    [Arguments(false, "terminate")]
    [Arguments(true, "graceful,terminate")]
    public async Task Only_a_registered_agent_gets_the_graceful_window(bool registered, string calls) {
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>());
        orch.GracefulExitWait = TimeSpan.FromMilliseconds(300);
        var runtime = new FakeHostedAgentRuntime("codex", emitsTerminalOutput: false) { NeverExitsOnItsOwn = true };
        var agent   = AgentOrchestratorHarness.SeedAcpAgent(orch, "agent-1", runtime);
        if (registered) agent.AcceptRegistration();

        await orch.HandleStopAgentForTest("agent-1");

        await Assert.That(string.Join(",", runtime.StopCalls)).IsEqualTo(calls);
    }
}
