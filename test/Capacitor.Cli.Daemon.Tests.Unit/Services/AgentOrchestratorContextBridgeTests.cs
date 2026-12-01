using Capacitor.Cli.Core;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Services.ContextLog;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// A launch asking for context tools, on a runtime claiming the reserved server, gets its own context token, one-shot
/// bridge file and server id; the agent's cleanup and every failed launch revoke the token and delete both files.
public class AgentOrchestratorContextBridgeTests {
    static LaunchAgentCommand Launch(string agentId, string repoPath, string[]? contextTools) => new(
        AgentId: agentId, Prompt: "work", Model: "default", Effort: null,
        RepoPath: repoPath, Tools: null, AttachmentIds: null, Vendor: "antigravity",
        ContextTools: contextTools);

    static SpyHostedAgentRuntimeFactory Claiming(Exception? startThrow = null) =>
        new("antigravity") {
            SupportsUnattended = true,
            ContextClaims = [HostedVendorCapabilities.ReservedServer], StartThrow = startThrow,
            OnContext     = ctx => { if (ctx.ContextServer is { } server) ContextServerConfigFiles.WriteClaude(server, "kcap"); }
        };

    static string[] ConfigFiles(AgentOrchestrator orch) {
        var dir = Path.Combine(orch.PidRecordRootForTest, "context-mcp");
        return Directory.Exists(dir) ? Directory.GetFiles(dir) : [];
    }

    static string[] BridgeFiles(AgentOrchestrator orch) {
        var dir = Path.Combine(orch.PidRecordRootForTest, "context-bridge");
        return Directory.Exists(dir) ? Directory.GetFiles(dir) : [];
    }

    [Test, NotInParallel("LocalPermissionBridgeTests")]
    public async Task A_launch_with_context_tools_holds_a_token_and_a_file_until_cleanup() {
        using var repoPath = GitRepo.CreateWithCommit();
        var factory = Claiming();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory], configure: AgentOrchestratorHarness.NameOwnKcap);
        var bridge = orch.PermissionBridgeForTest;
        await bridge.StartAsync(CancellationToken.None);

        try {
            await orch.HandleLaunchAgentForTest(Launch("ctx-1", repoPath, ["read_log"]));

            var held = orch.GetAgentForTest("ctx-1")!.ContextBridge;
            await Assert.That(held).IsNotNull();
            await Assert.That(held!.Url).IsNotEqualTo(bridge.BaseUrl);
            await Assert.That(await File.ReadAllTextAsync(held.File)).IsEqualTo(held.Url);
            await Assert.That(bridge.ContextTokenCountForTest).IsEqualTo(1);

            var server = orch.GetAgentForTest("ctx-1")!.ContextServer!;
            await Assert.That(factory.LastContext!.ContextServer).IsSameReferenceAs(server);
            await Assert.That(server.BridgeFile).IsEqualTo(held.File);
            await Assert.That(server.Tools).IsEquivalentTo(["read_log"]);
            await Assert.That(File.Exists(server.ConfigPath)).IsTrue();

            await orch.CleanupAgentForTest("ctx-1");

            await Assert.That(bridge.ContextTokenCountForTest).IsEqualTo(0);
            await Assert.That(File.Exists(held.File)).IsFalse();
            await Assert.That(File.Exists(server.ConfigPath)).IsFalse();
        } finally {
            await bridge.DisposeAsync();
        }
    }

    [Test, NotInParallel("LocalPermissionBridgeTests")]
    public async Task A_vendor_not_claiming_the_reserved_server_launches_without_it_and_says_so() {
        using var repoPath = GitRepo.CreateWithCommit();
        var factory = new SpyHostedAgentRuntimeFactory("antigravity") { SupportsUnattended = true };
        var logger  = new CapturingLogger<AgentOrchestrator>();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory], configure: AgentOrchestratorHarness.NameOwnKcap, logger: logger);
        var bridge = orch.PermissionBridgeForTest;
        await bridge.StartAsync(CancellationToken.None);

        try {
            await orch.HandleLaunchAgentForTest(Launch("ctx-ignored", repoPath, ["read_log"]));

            await Assert.That(factory.StartCalls).IsEqualTo(1);
            await Assert.That(factory.LastContext!.ContextServer).IsNull();
            await Assert.That(bridge.ContextTokenCountForTest).IsEqualTo(0);
            await Assert.That(logger.Entries.Any(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Information
                                                   && e.Message.Contains("ctx-ignored")
                                                   && e.Message.Contains("antigravity")
                                                   && e.Message.Contains("context tools are ignored"))).IsTrue();
        } finally {
            await bridge.DisposeAsync();
        }
    }

    /// <summary>A kcap left to PATH may be a build without <c>mcp context</c>, so a server asking for context tools
    /// regardless, as from a stale advertisement, gets no server and no token.</summary>
    [Test, NotInParallel("LocalPermissionBridgeTests")]
    public async Task A_launch_with_no_own_kcap_mints_nothing() {
        using var repoPath = GitRepo.CreateWithCommit();
        var factory = Claiming();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory], configure: c => c.CapacitorPath = "kcap");
        var bridge = orch.PermissionBridgeForTest;
        await bridge.StartAsync(CancellationToken.None);

        try {
            await orch.HandleLaunchAgentForTest(Launch("ctx-path", repoPath, ["read_log"]));

            await Assert.That(factory.StartCalls).IsEqualTo(1);
            await Assert.That(factory.LastContext!.ContextServer).IsNull();
            await Assert.That(bridge.ContextTokenCountForTest).IsEqualTo(0);
            await Assert.That(BridgeFiles(orch)).IsEmpty();
        } finally {
            await bridge.DisposeAsync();
        }
    }

    [Test, NotInParallel("LocalPermissionBridgeTests")]
    public async Task A_launch_without_context_tools_mints_nothing() {
        using var repoPath = GitRepo.CreateWithCommit();
        var factory = Claiming();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory], configure: AgentOrchestratorHarness.NameOwnKcap);
        var bridge = orch.PermissionBridgeForTest;
        await bridge.StartAsync(CancellationToken.None);

        try {
            await orch.HandleLaunchAgentForTest(Launch("ctx-none", repoPath, null));

            await Assert.That(orch.GetAgentForTest("ctx-none")!.ContextBridge).IsNull();
            await Assert.That(factory.LastContext!.ContextServer).IsNull();
            await Assert.That(bridge.ContextTokenCountForTest).IsEqualTo(0);
            await Assert.That(BridgeFiles(orch)).IsEmpty();
        } finally {
            await bridge.DisposeAsync();
        }
    }

    [Test, NotInParallel("LocalPermissionBridgeTests")]
    public async Task A_failed_launch_leaves_no_token_and_no_file() {
        using var repoPath = GitRepo.CreateWithCommit();
        var server  = new CaptureServerConnection();
        var factory = Claiming(new InvalidOperationException("spawn failed"));

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory], configure: AgentOrchestratorHarness.NameOwnKcap);
        var bridge = orch.PermissionBridgeForTest;
        await bridge.StartAsync(CancellationToken.None);

        try {
            await orch.HandleLaunchAgentForTest(Launch("ctx-fail", repoPath, ["read_log"]));

            await Assert.That(factory.StartCalls).IsEqualTo(1);
            await Assert.That(server.LaunchFailedCalls.Count).IsEqualTo(1);
            await Assert.That(bridge.ContextTokenCountForTest).IsEqualTo(0);
            await Assert.That(BridgeFiles(orch)).IsEmpty();
            await Assert.That(factory.LastContext!.ContextServer).IsNotNull();
            await Assert.That(ConfigFiles(orch)).IsEmpty();
        } finally {
            await bridge.DisposeAsync();
        }
    }

    [Test, NotInParallel("LocalPermissionBridgeTests")]
    public async Task A_runtime_without_the_reserved_claim_gets_no_server_and_mints_nothing() {
        using var repoPath = GitRepo.CreateWithCommit();
        var factory = new SpyHostedAgentRuntimeFactory("antigravity");

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory], configure: AgentOrchestratorHarness.NameOwnKcap);
        var bridge = orch.PermissionBridgeForTest;
        await bridge.StartAsync(CancellationToken.None);

        try {
            await orch.HandleLaunchAgentForTest(Launch("ctx-unclaimed", repoPath, ["read_log"]));

            await Assert.That(factory.LastContext!.ContextServer).IsNull();
            await Assert.That(orch.GetAgentForTest("ctx-unclaimed")!.ContextBridge).IsNull();
            await Assert.That(bridge.ContextTokenCountForTest).IsEqualTo(0);
            await Assert.That(BridgeFiles(orch)).IsEmpty();
        } finally {
            await bridge.DisposeAsync();
        }
    }

    [Test, NotInParallel("LocalPermissionBridgeTests")]
    public async Task A_relaunch_gets_a_fresh_server_id_and_bridge_file() {
        using var repoPath = GitRepo.CreateWithCommit();
        var factory = Claiming();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory], configure: AgentOrchestratorHarness.NameOwnKcap);
        var bridge = orch.PermissionBridgeForTest;
        await bridge.StartAsync(CancellationToken.None);

        try {
            await orch.HandleLaunchAgentForTest(Launch("ctx-again", repoPath, ["read_log"]));
            var first = factory.LastContext!.ContextServer!;
            await orch.CleanupAgentForTest("ctx-again");

            await orch.HandleLaunchAgentForTest(Launch("ctx-again", repoPath, ["read_log"]));
            var second = factory.LastContext!.ContextServer!;

            await Assert.That(second.ServerId).IsNotEqualTo(first.ServerId);
            await Assert.That(second.BridgeFile).IsNotEqualTo(first.BridgeFile);
            await Assert.That(second.ServerId).StartsWith(ContextServerWire.ServerIdPrefix);
        } finally {
            await bridge.DisposeAsync();
        }
    }

    /// The launch's own token carries its post_reply to the server, stamped with the launch's agent id.
    [Test, NotInParallel("LocalPermissionBridgeTests")]
    public async Task A_reply_on_the_launchs_token_reaches_the_server_as_that_agent() {
        using var repoPath = GitRepo.CreateWithCommit();
        var server = new CaptureServerConnection();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [Claiming()], configure: AgentOrchestratorHarness.NameOwnKcap);
        var bridge = orch.PermissionBridgeForTest;
        await bridge.StartAsync(CancellationToken.None);

        try {
            await orch.HandleLaunchAgentForTest(Launch("ctx-reply", repoPath, [ContextServerWire.ReadLog, ContextServerWire.PostReply]));
            var url = orch.GetAgentForTest("ctx-reply")!.ContextBridge!.Url;

            using var client   = new HttpClient();
            using var response = await client.PostAsync(url + ContextServerWire.PostReplyLeaf, new StringContent(
                """{"turn_id":"6f1c2b4e-0a7d-4d55-9a3e-1c2d3e4f5a6b","text":"x","agent_id":"agent-m"}""",
                System.Text.Encoding.UTF8, "application/json"));

            await Assert.That(response.IsSuccessStatusCode).IsTrue();
            await Assert.That(server.GroupChatReplies.Single().AgentId).IsEqualTo("ctx-reply");
        } finally {
            await bridge.DisposeAsync();
        }
    }

    [Test, NotInParallel("LocalPermissionBridgeTests")]
    public async Task The_resume_ledger_keeps_the_launchs_context_tools() {
        using var repoPath = GitRepo.CreateWithCommit();
        var factory = Claiming();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory], configure: AgentOrchestratorHarness.NameOwnKcap);
        var bridge = orch.PermissionBridgeForTest;
        await bridge.StartAsync(CancellationToken.None);

        try {
            await orch.HandleLaunchAgentForTest(Launch("ctx-ledger", repoPath, ["read_log"]));

            await Assert.That(orch.ResumeLedger!.TryRead("ctx-ledger")!.Launch.ContextTools!).IsEquivalentTo(["read_log"]);
        } finally {
            await bridge.DisposeAsync();
        }
    }

    /// Only an interactive launch carries the reserved server, so a review launch mints no token and writes no file.
    [Test, NotInParallel("LocalPermissionBridgeTests")]
    public async Task A_review_flow_launch_gets_no_server_and_mints_nothing() {
        using var repoPath = GitRepo.CreateWithCommit();
        var factory = Claiming();

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory], configure: AgentOrchestratorHarness.NameOwnKcap);
        var bridge = orch.PermissionBridgeForTest;
        await bridge.StartAsync(CancellationToken.None);

        try {
            await orch.HandleLaunchAgentForTest(Launch("ctx-review", repoPath, ["read_log"]) with {
                Kind = LaunchKind.ReviewFlow, FlowRunId = "flow-1", FlowRole = "reviewer"
            });

            await Assert.That(factory.StartCalls).IsEqualTo(1);
            await Assert.That(factory.LastContext!.IsReviewFlow).IsTrue();
            await Assert.That(factory.LastContext!.ContextServer).IsNull();
            await Assert.That(bridge.ContextTokenCountForTest).IsEqualTo(0);
            await Assert.That(BridgeFiles(orch)).IsEmpty();
        } finally {
            await bridge.DisposeAsync();
        }
    }
}
