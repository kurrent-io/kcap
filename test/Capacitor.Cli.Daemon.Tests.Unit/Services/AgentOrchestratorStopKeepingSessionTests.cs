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

    AgentOrchestrator Build(CaptureServerConnection server, bool resumes = true) => AgentOrchestratorHarness.BuildOrchestrator(
        server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(), extraRuntimeFactories: [new InPlaceResumeFactory(resumes)],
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

    /// <summary>A kept session's hook-started watcher is asked to stop before the agent is, so it neither sees its parent
    /// exit and posts <c>parent_exited</c> nor tails the transcript the relaunched agent goes on writing. Any other stop
    /// leaves the watcher to its own parent-exit end.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Only_a_kept_stop_stops_the_sessions_watcher_and_before_the_agent(bool keep) {
        var server = new CaptureServerConnection();
        await using var orch = Build(server);
        var runtime = new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: false);
        var agent = Seed(orch, "host", runtime);
        agent.SessionId = "01a23566-f474-7f30-9a1c-727096da71ac";
        List<(string Key, int StopsBefore)> asked = [];
        orch.RequestSessionWatcherStop = (key, agentId) => { lock (runtime.StopCalls) asked.Add(($"{key}/{agentId}", runtime.StopCalls.Count)); };

        if (keep) await Keep(orch, "host");
        else await orch.HandleServerStopAgentForTest("host").WaitAsync(HangGuard);

        List<(string, int)> expected = keep ? [("01a23566f4747f309a1c727096da71ac/host", 0)] : [];
        await Assert.That(asked).IsEquivalentTo(expected);
    }

    /// <summary>The daemon reaches the watcher where a hook under its config root put it, the <c>watchers</c> directory
    /// beside its config: it marks the kept agent there and the watcher process gets SIGTERM.</summary>
    [Test, ExcludeOn(TUnit.Core.Enums.OS.Windows)]
    public async Task A_kept_stop_signals_the_watcher_the_hook_started_under_the_config_root() {
        ConfigRoot? root = null;
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            extraRuntimeFactories: [new InPlaceResumeFactory(true)], configure: c => { c.Store = Store.Store; root = c.ConfigRoot; });
        var agent = Seed(orch, "host");
        agent.SessionId = "01a23566-f474-7f30-9a1c-727096da71ac";
        const string key = "01a23566f4747f309a1c727096da71ac";
        var watchers = Directory.CreateDirectory(root!.Path("watchers")).FullName;
        using var watcher = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sleep", "30") { UseShellExecute = false })!;

        try {
            await File.WriteAllTextAsync(Path.Combine(watchers, $"{key}.pid"), $"{watcher.Id}\n{PidIdentity.Capture(watcher.Id)}\n");

            await Keep(orch, "host");
            await watcher.WaitForExitAsync().WaitAsync(HangGuard);

            await Assert.That(await File.ReadAllTextAsync(Path.Combine(watchers, $"{key}.kept-stop"))).IsEqualTo("host");
        } finally {
            if (!watcher.HasExited) watcher.Kill();
        }
    }

    /// <summary>A keep whose agent survives its terminate falls back to an ordinary stop: its watcher is already asked to
    /// stop, so a session left kept would stay open with nothing recording or ending it. The daemon's own end covers it
    /// once the agent goes.</summary>
    [Test]
    public async Task A_keep_whose_agent_will_not_die_falls_back_to_an_ordinary_stop() {
        var server = new CaptureServerConnection();
        await using var orch = Build(server);
        orch.GracefulExitWait = TimeSpan.FromMilliseconds(100);
        var runtime = new FakeHostedAgentRuntime("cursor", emitsTerminalOutput: false) { NeverExitsOnItsOwn = true, IgnoresTerminate = true };
        var agent = Seed(orch, "stuck", runtime);

        await Keep(orch, "stuck");

        await Assert.That(runtime.HasExited).IsFalse();
        await Assert.That((agent.PendingEndReason, agent.StopDetail)).IsEqualTo(("agent_stopped", "agent_stopped"));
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
