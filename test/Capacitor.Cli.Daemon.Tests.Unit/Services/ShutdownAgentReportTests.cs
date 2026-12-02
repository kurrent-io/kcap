using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Services.ContextLog;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>
/// What a daemon says about its agents on the way out. The transport dropping tells the server a
/// daemon went away; it says nothing about the agents it was hosting, and a successor reconnecting
/// under the same name re-binds those retained entries onto its own connection — leaving sessions
/// the surface still composes into and a Stop with nothing to act on.
/// </summary>
public class ShutdownAgentReportTests {
    [Test]
    public async Task Disposing_reports_every_live_agent_ended_with_a_shutdown_reason_held_by_this_process() {
        var server = new CaptureServerConnection();
        var orch   = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(), configure: c => c.InstanceId = "instance-now");
        orch.ShutdownIntent = ShutdownIntent.EndAgents;

        orch.SeedAgentForTest("shutdown-1", status: "Running");
        orch.SeedAgentForTest("shutdown-2", status: "Running");

        await orch.DisposeAsync();

        foreach (var id in new[] { "shutdown-1", "shutdown-2" }) {
            await Assert.That(server.ShutdownReports)
                .Contains((id, "Failed", AgentOrchestrator.DaemonShutdownStopReason, false));
            await Assert.That(server.ShutdownReportRunInstances).Contains((id, "instance-now"));
        }
    }

    /// <summary>The token is the whole point: every other method on the real connection bakes in
    /// ApplicationStopping, which is cancelled before this teardown runs, so a report made on it
    /// would send nothing and report success for having done so.</summary>
    [Test]
    public async Task The_report_is_made_on_a_token_that_is_still_live() {
        var server = new CaptureServerConnection();
        var orch   = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>());
        orch.ShutdownIntent = ShutdownIntent.EndAgents;

        orch.SeedAgentForTest("live-token-1", status: "Running");

        await orch.DisposeAsync();

        await Assert.That(server.ShutdownReports).IsNotEmpty();
        await Assert.That(server.ShutdownReports.All(r => !r.TokenAlreadyCancelled)).IsTrue();
    }

    /// <summary>Plain <c>kcap daemon stop</c>. The end would bring back what the person's disable deleted, and the rest of
    /// the report goes out, since it names the agent and carries nothing of the session.</summary>
    [Test]
    public async Task A_disabled_sessions_shutdown_report_ends_no_session() {
        const string disabled = "0123456789abcdef0123456789abcdef";
        ConfigRoot? root = null;
        var server = new CaptureServerConnection();
        var orch   = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(), configure: config => root = config.ConfigRoot);
        orch.ShutdownIntent = ShutdownIntent.EndAgents;

        orch.SeedAgentForTest("marked", status: "Running").SessionId  = disabled;
        orch.SeedAgentForTest("control", status: "Running").SessionId = "fedcba9876543210fedcba9876543210";
        DisabledSessions.Mark(disabled, root!);
        await Assert.That(server.IsDisabledByPerson(disabled)).IsTrue();

        await orch.DisposeAsync();

        await Assert.That(server.ShutdownSessionEnds).IsEquivalentTo(new[] { "control" });
        await Assert.That(server.ShutdownReports.Select(report => report.AgentId)).Contains("marked");
    }

    /// <summary>Plain <c>kcap daemon stop</c> with a group participant on it: the group relaunches the participant into its
    /// session, which a claim refuses once ended, so a vendor that resumes in place keeps it and says so; any other agent
    /// ends as always.</summary>
    [Test]
    public async Task An_end_agents_shutdown_keeps_a_group_participants_session_for_the_groups_relaunch() {
        var server = new CaptureServerConnection();
        var orch   = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(), extraRuntimeFactories: [new InPlaceResumeFactory()]);
        orch.ShutdownIntent = ShutdownIntent.EndAgents;

        var tools = new ContextServerLaunch("ctx", "/bridge", ["read_log"], "/config");
        var participant = AgentOrchestratorHarness.SeedAcpAgent(
            orch, "participant", new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: false), contextServer: tools);
        AgentOrchestratorHarness.SeedAcpAgent(orch, "own", new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: false));

        await orch.DisposeAsync();

        await Assert.That(server.ShutdownSessionEnds).IsEquivalentTo(new[] { "own" });
        await Assert.That(server.ShutdownUnregisterReasons).Contains(("participant", AgentOrchestrator.KeptSessionStopDetail));
        await Assert.That(server.ShutdownUnregisterReasons).Contains(("own", AgentOrchestrator.DaemonShutdownStopReason));
        await Assert.That(participant.PendingEndReason).IsEqualTo(AgentOrchestrator.StoppedKeepingSessionReason);
    }

    /// <summary>A private participant, one whose vendor cannot resume in place, and one a stop already reached are not kept:
    /// nothing could resume the first two, and the stop under way decides the third's end.</summary>
    [Test]
    [Arguments("private")]
    [Arguments("no-resume")]
    [Arguments("stopping")]
    public async Task An_end_agents_shutdown_keeps_no_participant_session_nothing_resumes(string exclusion) {
        var server = new CaptureServerConnection();
        var orch   = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            extraRuntimeFactories: [new InPlaceResumeFactory(resumes: exclusion != "no-resume")]);
        orch.ShutdownIntent = ShutdownIntent.EndAgents;

        var agent = AgentOrchestratorHarness.SeedAcpAgent(orch, "participant", new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: false),
            isPrivate: exclusion == "private", contextServer: new ContextServerLaunch("ctx", "/bridge", ["read_log"], "/config"));
        if (exclusion == "stopping") agent.StopRequested = true;

        await orch.DisposeAsync();

        await Assert.That(agent.PendingEndReason).IsNotEqualTo(AgentOrchestrator.StoppedKeepingSessionReason);
        await Assert.That(agent.StopDetail).IsNotEqualTo(AgentOrchestrator.KeptSessionStopDetail);
        if (exclusion != "private") await Assert.That(server.ShutdownSessionEnds).Contains("participant");
    }

    /// <summary>An agent whose own finalizer already ran has reported its real ending; a second stop
    /// event over the top of it would be less true, and its unregister races that finalizer's.</summary>
    [Test]
    public async Task An_already_finalized_agent_is_not_reported_again() {
        var server = new CaptureServerConnection();
        var orch   = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>());
        orch.ShutdownIntent = ShutdownIntent.EndAgents;

        orch.SeedAgentForTest("done-1", status: "Completed");

        await orch.DisposeAsync();

        await Assert.That(server.ShutdownReports.Any(r => r.AgentId == "done-1")).IsFalse();
    }

    /// <summary>A private agent was never registered, so there is nothing to end and nobody to tell.</summary>
    [Test]
    public async Task A_private_agent_is_not_reported() {
        var server = new CaptureServerConnection();
        var orch   = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>());
        orch.ShutdownIntent = ShutdownIntent.EndAgents;

        orch.SeedAgentForTest("private-1", status: "Running", isPrivate: true);

        await orch.DisposeAsync();

        await Assert.That(server.ShutdownReports.Any(r => r.AgentId == "private-1")).IsFalse();
    }

    /// <summary>A keep-agents shutdown only spares the agents it stops for resume: a flow participant
    /// has no resume, so it ends and is reported as it always was.</summary>
    [Test]
    public async Task A_keep_agents_shutdown_still_reports_a_non_interactive_agent() {
        var server = new CaptureServerConnection();
        var orch   = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>());

        orch.SeedAgentForTest("flow-1", LaunchKind.ReviewFlow, flowRunId: "run-1", flowRole: "reviewer");

        await orch.DisposeAsync();

        await Assert.That(server.ShutdownReports)
            .Contains(("flow-1", "Failed", AgentOrchestrator.DaemonShutdownStopReason, false));
    }

    /// <summary>A server that has stopped answering must not hold a shutdown open: the budget is a
    /// ceiling on the whole pass, and teardown continues past it either way.</summary>
    [Test]
    public async Task A_hung_server_does_not_hold_shutdown_past_the_budget() {
        var server = new CaptureServerConnection { ShutdownReportHangs = true };
        var orch   = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>());
        orch.ShutdownIntent = ShutdownIntent.EndAgents;
        await Assert.That(orch.ShutdownReportBudget).IsEqualTo(TimeSpan.FromSeconds(5));
        orch.ShutdownReportBudget = TimeSpan.FromMilliseconds(200);

        orch.SeedAgentForTest("hung-1", status: "Running");

        var started = DateTime.UtcNow;
        await orch.DisposeAsync();
        var elapsed = DateTime.UtcNow - started;

        await Assert.That(elapsed).IsLessThan(orch.ShutdownReportBudget + TimeSpan.FromSeconds(3));
    }
}
