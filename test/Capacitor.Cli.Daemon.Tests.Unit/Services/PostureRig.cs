using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Daemon.Harness.Claude;
using Capacitor.Cli.Daemon.Harness.Codex;
using Capacitor.Cli.Daemon.Harness.Pi;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>One hosted agent launched through the orchestrator, with the posture handler that answers for it; and the
/// real runtime factories the posture advertisement is built from.</summary>
sealed class PostureRig : IAsyncDisposable {
    public const string Id = "posture-agent";

    readonly GitRepo _repo;

    PostureRig(GitRepo repo, AgentOrchestrator orch, SpyHostedAgentRuntimeFactory factory) {
        _repo   = repo;
        Orch    = orch;
        Factory = factory;
    }

    public AgentOrchestrator            Orch    { get; }
    public SpyHostedAgentRuntimeFactory Factory { get; }
    public string                       AgentId { get; } = Id;
    public SetAgentPostureHandler       Handler => Orch.Postures;
    public AgentPostureState            State   => Orch.GetAgentForTest(Id)!.Posture;
    public FakeHostedAgentRuntime       Runtime => Factory.LastRuntime!;

    public static LaunchAgentCommand Launch(string repoPath, string? posture) => new(
        AgentId: Id, Prompt: "work", Model: "default", Effort: null,
        RepoPath: repoPath, Tools: null, AttachmentIds: null, Vendor: "antigravity", Posture: posture);

    public static Task<PostureRig> Agent(string? posture, bool appliesLive, bool enforces = true) =>
        Agent(posture, appliesLive, new AgentPostureEnforcement(enforces, appliesLive));

    /// <summary>An agent whose runtime cannot change posture live, under <paramref name="enforcement"/>.</summary>
    public static async Task<PostureRig> Agent(string? posture, bool appliesLive, AgentPostureEnforcement enforcement) {
        var repo    = GitRepo.CreateWithCommit();
        var factory = new SpyHostedAgentRuntimeFactory("antigravity") {
            SupportsUnattended = true, AppliesPostureLive = appliesLive, PostureEnforcement = enforcement,
        };
        var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repo, extraRuntimeFactories: [factory]);
        await orch.HandleLaunchAgentForTest(Launch(repo, posture));

        return new PostureRig(repo, orch, factory);
    }

    public static readonly IReadOnlyDictionary<string, string?> TestedVersions = new Dictionary<string, string?>(StringComparer.Ordinal);

    /// <summary>The named runtime as the only available vendor: <c>codex-app-server</c> and <c>codex-pty</c> are the
    /// Codex factory with its interactive transport resolved to app-server or PTY.</summary>
    public static Dictionary<string, IHostedAgentRuntimeFactory> Available(string name, TempHome home) {
        var harnesses = TestHarnesses.Under(home);
        IHostedAgentRuntimeFactory factory = name switch {
            "claude" => new PtyHostedAgentRuntimeFactory(
                new ClaudeLauncher(new DaemonConfig { ClaudePath = "claude" }, harnesses, NullLogger<ClaudeLauncher>.Instance) { ReadHelp = static _ => null },
                new SpyPtyProcessFactory(), NullLogger<PtyHostedAgentRuntimeFactory>.Instance, TimeProvider.System, home),
            "codex-app-server" => Codex(harnesses, home, appServer: true),
            "codex-pty"        => Codex(harnesses, home, appServer: false),
            "pi"               => new PiRpcHostedAgentRuntimeFactory(new DaemonConfig(), NullLoggerFactory.Instance, TimeProvider.System),
            _                  => throw new ArgumentOutOfRangeException(nameof(name), name, null),
        };

        return new Dictionary<string, IHostedAgentRuntimeFactory>(StringComparer.Ordinal) { [factory.Vendor] = factory };
    }

    static CodexHostedAgentRuntimeFactory Codex(HarnessRegistry harnesses, TempHome home, bool appServer) {
        var config = new DaemonConfig { CodexPath = "codex", CapacitorPath = "kcap" };
        config.AcknowledgedCodexResolution = new(1, appServer, CodexTransportDecision.VersionFloor, appServer, null);
        var launcher = new CodexLauncher(config, harnesses, NullLogger<CodexLauncher>.Instance);

        return new CodexHostedAgentRuntimeFactory(launcher,
            new PtyHostedAgentRuntimeFactory(launcher, new SpyPtyProcessFactory(), NullLogger<PtyHostedAgentRuntimeFactory>.Instance,
                TimeProvider.System, home),
            config, NullLoggerFactory.Instance, TimeProvider.System);
    }

    public async ValueTask DisposeAsync() {
        await Orch.DisposeAsync();
        _repo.Dispose();
    }
}
