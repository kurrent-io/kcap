using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Harness.Antigravity;
using Capacitor.Cli.Daemon.Harness.Antigravity.Engine;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity;

public class AntigravityRuntimeRouterTests {
    static readonly AntigravityAppEngine Installed = new("/Applications/Antigravity.app/Contents/Resources/bin/language_server", "2.0.1");

    [TempDir] public required TempDir Tmp { get; init; }

    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }

    /// <summary>Both routes over seams that record which one a launch reached and then refuse it.</summary>
    sealed class Rig {
        public bool    AgyInstalled;
        public bool    AppInstalled;
        public string? Launched;

        public AntigravityRuntimeRouter Router(DaemonConfig config) => new(
            new AntigravityHostedAgentRuntimeFactory(
                config, NullLoggerFactory.Instance, TimeProvider.System,
                turnSource: (_, _) => {
                    Launched = "agy";
                    throw new NotSupportedException("the launch itself is not under test");
                },
                binaryExists: _ => AgyInstalled,
                resolveVersion: _ => "1.1.10",
                macHost: false, windowsHost: false),
            new AntigravityEngineRuntimeFactory(
                config, NullLoggerFactory.Instance, TimeProvider.System,
                findEngine: () => AppInstalled ? Installed : null,
                startProcess: (_, _, _, _, _) => {
                    Launched = "engine";
                    throw new NotSupportedException("the launch itself is not under test");
                },
                macHost: false));
    }

    DaemonConfig Config() {
        var config = new DaemonConfig {
            Name            = "test-daemon",
            Store           = Daemons.Store,
            Binaries        = TestBinaries.None,
            AntigravityPath = "agy"
        };

        // agy refuses every launch below its recorded minimum; without one the agy arm would refuse before routing shows.
        AntigravityHostedAgentRuntimeFactory.VersionStoreFor(config).Affirm("1.1.10");

        return config;
    }

    RuntimeStartContext Ctx() => new(
        AgentId: "agent-1", Vendor: "antigravity", SourceRepoPath: "/repo",
        Worktree: new WorktreeInfo(Path: Tmp.PathTo("worktree"), Branch: "b", SourceRepo: "/repo"),
        Prompt: "do the thing", Model: null, Effort: null, Tools: null,
        IsReview: false, IsReviewFlow: false, Review: null, Cols: 80, Rows: 24,
        ServerUrl: "http://kcap.test", DaemonBridgeUrl: null, CapacitorPath: "/usr/local/bin/kcap");

    static async Task Launch(AntigravityRuntimeRouter router, RuntimeStartContext ctx) {
        try {
            await router.StartAsync(ctx, CancellationToken.None);
        } catch (Exception e) when (e is InvalidOperationException or NotSupportedException) {
            // Expected: both seams refuse once they have recorded the route.
        }
    }

    [Test]
    public async Task Agy_present_routes_to_agy_even_with_app() {
        var rig    = new Rig { AgyInstalled = true, AppInstalled = true };
        var config = Config();
        var router = rig.Router(config);

        await Launch(router, Ctx());

        await Assert.That(rig.Launched).IsEqualTo("agy");
        await Assert.That(router.CliPath).IsEqualTo(config.AntigravityPath);
        await Assert.That(((IHostedAgentRuntimeFactory)router).SupportsRestartResume(null)).IsTrue();
    }

    [Test]
    public async Task Agy_missing_app_present_routes_to_engine() {
        var rig    = new Rig { AppInstalled = true };
        var router = rig.Router(Config());

        await Launch(router, Ctx());

        await Assert.That(router.IsAvailable()).IsTrue();
        await Assert.That(rig.Launched).IsEqualTo("engine");
        await Assert.That(router.CliPath).IsEqualTo(Installed.BinaryPath);
        await Assert.That(((IHostedAgentRuntimeFactory)router).SupportsRestartResume(null)).IsFalse();
    }

    /// <summary>The ledger names the engine's transport, so a restart after agy was installed still asks the engine,
    /// which cannot resume; agy would be handed a conversation it never created.</summary>
    [Test]
    public async Task Recorded_engine_transport_is_not_resumed_even_with_agy() {
        IHostedAgentRuntimeFactory router = new Rig { AgyInstalled = true, AppInstalled = true }.Router(Config());

        await Assert.That(router.SupportsRestartResume(AntigravityEngineRuntime.Transport)).IsFalse();
        await Assert.That(router.SupportsReviewerRestartResume(AntigravityEngineRuntime.Transport, WorkLocation.OwnedWorktree)).IsFalse();
        await Assert.That(router.ResumesIdleWithoutPrompt(AntigravityEngineRuntime.Transport)).IsFalse();

        // The control: agy's own agents keep resuming on agy.
        await Assert.That(router.SupportsRestartResume("pty")).IsTrue();
    }

    [Test]
    public async Task Neither_is_unavailable() {
        var router = new Rig().Router(Config());

        await Assert.That(router.IsAvailable()).IsFalse();
    }

    /// <summary>A member left to the interface's default would answer for neither route, whatever the routes say.</summary>
    [Test]
    public async Task Every_factory_member_is_forwarded_not_defaulted() {
        var map = typeof(AntigravityRuntimeRouter).GetInterfaceMap(typeof(IHostedAgentRuntimeFactory));

        var defaulted = map.TargetMethods
            .Where(m => m.DeclaringType != typeof(AntigravityRuntimeRouter))
            .Select(m => m.Name)
            .ToArray();

        await Assert.That(defaulted).IsEmpty();
    }
}
