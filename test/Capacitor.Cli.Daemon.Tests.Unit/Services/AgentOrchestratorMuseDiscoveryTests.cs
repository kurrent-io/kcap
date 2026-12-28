using System.Collections.Frozen;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Muse;
using Capacitor.Cli.Daemon.Harness.Muse;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Harness.Muse;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

public class AgentOrchestratorMuseDiscoveryTests {
    const string SessionId = "01a13695-0736-75d0-8f4e-f121585b8453";

    /// <summary>A Muse runtime carries no transcript, so the session id comes from the hosted-session
    /// marker the factory wrote, once Muse has created the session's log.</summary>
    [Test]
    public async Task A_hosted_muse_agent_is_linked_to_the_session_its_marker_names() {
        using var repoPath = GitRepo.CreateWithCommit();
        var server = new CaptureServerConnection();
        DaemonConfig? config = null;
        var factory = new MarkingMuseFactory(() => config!);

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory], configure: c => config = c);

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-muse", repoPath) with { Vendor = "muse" });
        await WaitHarness.PollUntilAsync(() => orch.SnapshotAgentsForStatus().Single().SessionId is not null);

        var row = orch.SnapshotAgentsForStatus().Single();
        await Assert.That(row.SessionId).IsEqualTo(SessionId.Replace("-", ""));
        await Assert.That(row.TranscriptPath).IsEqualTo(factory.LogPath);
        await Assert.That(orch.DiscoveryStartsForTest).IsEqualTo(1);
    }

    /// <summary>Muse's session is recorded by hooks, yet its approvals reach a person only as interactions the server
    /// admits for a bound session: the launch binds it once the server holds the agent, and an approval is then asked.</summary>
    [Test]
    public async Task A_hosted_muse_agent_binds_its_session_so_an_approval_reaches_the_person() {
        using var repoPath = GitRepo.CreateWithCommit();
        var server  = new CaptureServerConnection();
        var factory = new ScriptedMuseFactory();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-muse-bind", repoPath) with { Vendor = "muse" });
        await WaitHarness.PollUntilAsync(() => { lock (server.AcpCallOrder) return server.AcpSessionStartedCalls.Count > 0; });

        List<string> order;
        lock (server.AcpCallOrder) order = server.AcpCallOrder.Where(e => e is "register:agent-muse-bind" or "bind:agent-muse-bind").ToList();
        await Assert.That(order).IsEquivalentTo(
            new[] { "register:agent-muse-bind", "bind:agent-muse-bind" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);

        var bind = server.AcpSessionStartedCalls.Single();
        await Assert.That(bind.Vendor).IsEqualTo("muse");
        await Assert.That(bind.AcpSessionId).IsEqualTo(factory.Runtime!.Session!.SessionId);

        factory.Host.Process.Push(MuseMspWire.ApprovalRequested);
        var decide = await factory.Host.WaitForWriteAsync("approval/decide");

        await Assert.That((string?)decide["params"]!["choiceId"]).IsEqualTo("allow_once");
        await Assert.That(factory.Asked.Single().AcpSessionId).IsEqualTo(bind.AcpSessionId);

        // Registered for a reconnect to bind again.
        await server.ReBindAcpSessionsAsync();
        await Assert.That(server.AcpSessionStartedCalls.Count).IsEqualTo(2);
    }

    sealed class ScriptedMuseFactory : IHostedAgentRuntimeFactory {
        public string Vendor             => "muse";
        public string CliPath            => "muse";
        public bool   SupportsUnattended => false;

        public MuseScriptedHost           Host    { get; } = new();
        public MuseMspHostedAgentRuntime? Runtime { get; private set; }
        public List<AcpInteractionRequest> Asked  { get; } = [];

        public bool IsAvailable() => true;

        public async Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) {
            const string minted = "01a136a0-0000-7000-8000-000000000001";

            Runtime = new MuseMspHostedAgentRuntime(Host.Process, NullLogger.Instance, ctx.AgentId, ctx.Worktree.Path, null, TimeProvider.System,
                (request, _) => {
                    lock (Asked) Asked.Add(request);
                    return Task.FromResult(new AcpInteractionDecision("allow", "allow_once", null, null, null, null));
                },
                new MuseLaunchPlan(false, ":ask-me", "onRequest", null, null, FrozenSet<string>.Empty, minted), "9.9.9");

            await Runtime.WaitForSessionReadyAsync(ct);

            return new HostedRuntimeStart(Runtime, McpConfigPath: null, Transcript: null);
        }
    }

    sealed class MarkingMuseFactory(Func<DaemonConfig> config) : IHostedAgentRuntimeFactory {
        public string  Vendor             => "muse";
        public string  CliPath            => "muse";
        public bool    SupportsUnattended => false;
        public string? LogPath            { get; private set; }

        public bool IsAvailable() => true;

        public Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) {
            var cfg = config();
            MuseHostedSessionMarker.Write(cfg.Home, new(SessionId, ctx.AgentId, ctx.DaemonId, ctx.DaemonEpoch, TimeProvider.System.GetUtcNow()));

            LogPath = new MusePaths(cfg.Home, null, null).SessionLogPath(SessionId, DateOnly.FromDateTime(TimeProvider.System.GetLocalNow().DateTime))!;
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.WriteAllText(LogPath, "");

            return Task.FromResult(new HostedRuntimeStart(new FakeHostedAgentRuntime("muse", emitsTerminalOutput: false), McpConfigPath: null, Transcript: null));
        }
    }
}
