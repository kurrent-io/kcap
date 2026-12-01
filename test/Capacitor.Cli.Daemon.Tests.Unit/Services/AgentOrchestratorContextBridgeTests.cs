using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// A launch asking for context tools gets its own context token and one-shot bridge file; the agent's cleanup and
/// every failed launch revoke the token and delete the file.
public class AgentOrchestratorContextBridgeTests {
    static LaunchAgentCommand Launch(string agentId, string repoPath, string[]? contextTools) => new(
        AgentId: agentId, Prompt: "work", Model: "default", Effort: null,
        RepoPath: repoPath, Tools: null, AttachmentIds: null, Vendor: "antigravity",
        ContextTools: contextTools);

    static string[] BridgeFiles(AgentOrchestrator orch) {
        var dir = Path.Combine(orch.PidRecordRootForTest, "context-bridge");
        return Directory.Exists(dir) ? Directory.GetFiles(dir) : [];
    }

    [Test, NotInParallel("LocalPermissionBridgeTests")]
    public async Task A_launch_with_context_tools_holds_a_token_and_a_file_until_cleanup() {
        using var repoPath = GitRepo.CreateWithCommit();
        var factory = new SpyHostedAgentRuntimeFactory("antigravity");

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);
        var bridge = orch.PermissionBridgeForTest;
        await bridge.StartAsync(CancellationToken.None);

        try {
            await orch.HandleLaunchAgentForTest(Launch("ctx-1", repoPath, ["read_log"]));

            var held = orch.GetAgentForTest("ctx-1")!.ContextBridge;
            await Assert.That(held).IsNotNull();
            await Assert.That(held!.Url).IsNotEqualTo(bridge.BaseUrl);
            await Assert.That(await File.ReadAllTextAsync(held.File)).IsEqualTo(held.Url);
            await Assert.That(bridge.ContextTokenCountForTest).IsEqualTo(1);

            await orch.CleanupAgentForTest("ctx-1");

            await Assert.That(bridge.ContextTokenCountForTest).IsEqualTo(0);
            await Assert.That(File.Exists(held.File)).IsFalse();
        } finally {
            await bridge.DisposeAsync();
        }
    }

    [Test, NotInParallel("LocalPermissionBridgeTests")]
    public async Task A_launch_without_context_tools_mints_nothing() {
        using var repoPath = GitRepo.CreateWithCommit();
        var factory = new SpyHostedAgentRuntimeFactory("antigravity");

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);
        var bridge = orch.PermissionBridgeForTest;
        await bridge.StartAsync(CancellationToken.None);

        try {
            await orch.HandleLaunchAgentForTest(Launch("ctx-none", repoPath, null));

            await Assert.That(orch.GetAgentForTest("ctx-none")!.ContextBridge).IsNull();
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
        var factory = new SpyHostedAgentRuntimeFactory("antigravity") { StartThrow = new InvalidOperationException("spawn failed") };

        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);
        var bridge = orch.PermissionBridgeForTest;
        await bridge.StartAsync(CancellationToken.None);

        try {
            await orch.HandleLaunchAgentForTest(Launch("ctx-fail", repoPath, ["read_log"]));

            await Assert.That(factory.StartCalls).IsEqualTo(1);
            await Assert.That(server.LaunchFailedCalls.Count).IsEqualTo(1);
            await Assert.That(bridge.ContextTokenCountForTest).IsEqualTo(0);
            await Assert.That(BridgeFiles(orch)).IsEmpty();
        } finally {
            await bridge.DisposeAsync();
        }
    }
}
