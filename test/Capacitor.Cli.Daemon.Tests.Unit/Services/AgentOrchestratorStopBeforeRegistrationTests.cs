using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>
/// A stop of an agent still launching kills it at once: the server has not registered it, or its first turn waits on a
/// source claim that has not settled. It has no session for a graceful exit to save, and the graceful window would hold
/// the execution lane every launch and stop shares.
/// </summary>
public class AgentOrchestratorStopBeforeRegistrationTests {
    [Test]
    [Arguments(false, false, null, "terminate")]
    [Arguments(true, false, null, "graceful,terminate")]
    [Arguments(true, true, null, "terminate")]
    [Arguments(true, true, true, "graceful,terminate")]
    public async Task Only_a_launched_agent_gets_the_graceful_window(bool registered, bool holdsFirstTurn, bool? bound, string calls) {
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>());
        orch.GracefulExitWait = TimeSpan.FromMilliseconds(300);
        var runtime = new FakeHostedAgentRuntime("codex", emitsTerminalOutput: false) {
            NeverExitsOnItsOwn = true, RequiresSourceClaimBeforeFirstTurn = holdsFirstTurn,
        };
        var agent = AgentOrchestratorHarness.SeedAcpAgent(orch, "agent-1", runtime);
        if (registered) agent.AcceptRegistration();
        agent.TranscriptBound = bound;

        await orch.HandleStopAgentForTest("agent-1");

        await Assert.That(string.Join(",", runtime.StopCalls)).IsEqualTo(calls);
    }
}
