using Capacitor.Cli.Core;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Capacitor.Models.Transcripts.ContextLog;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// A launch's context seed: the brief tier and no seed launch as usual without reading the seed; a native tier this
/// daemon cannot apply fails the launch with the coded reason the server relaunches on, leaving nothing minted.
public class AgentOrchestratorContextLaunchTests {
    static LaunchAgentCommand Cmd(string repoPath, string vendor, ContextSeedReference? seed, string[]? contextTools = null) => new(
        AgentId: "seed-1", Prompt: "work", Model: "default", Effort: null,
        RepoPath: repoPath, Tools: null, AttachmentIds: null, Vendor: vendor,
        ContextSeed: seed, ContextTools: contextTools);

    static SpyHostedAgentRuntimeFactory Factory(string vendor) =>
        new(vendor) { SupportsUnattended = true, ContextClaims = [HostedVendorCapabilities.ReservedServer] };

    static string[] FilesUnder(AgentOrchestrator orch, string dir) {
        var path = Path.Combine(orch.PidRecordRootForTest, dir);
        return Directory.Exists(path) ? Directory.GetFiles(path) : [];
    }

    [Test, NotInParallel("LocalPermissionBridgeTests")]
    [Arguments("cursor", ContextSeedTiers.NativeFile)]
    [Arguments("claude", ContextSeedTiers.NativeFile)]
    [Arguments("codex", ContextSeedTiers.NativeInject)]
    [Arguments("codex", "native_future")]
    public async Task A_native_seed_that_cannot_be_applied_fails_the_launch_coded(string vendor, string tier) {
        using var repoPath = GitRepo.CreateWithCommit();
        var server  = new CaptureServerConnection();
        var factory = Factory(vendor);
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);

        await orch.HandleLaunchAgentForTest(Cmd(repoPath, vendor, new("g1", tier)));

        await Assert.That(server.LaunchFailedCalls.Single().Reason).StartsWith("context_seed_unavailable:");
        await Assert.That(factory.StartCalls).IsEqualTo(0);
    }

    [Test, NotInParallel("LocalPermissionBridgeTests")]
    [Arguments(ContextSeedTiers.Brief)]
    [Arguments(ContextSeedTiers.None)]
    public async Task A_brief_tier_reads_no_seed(string tier) {
        using var repoPath = GitRepo.CreateWithCommit();
        var server  = new CaptureServerConnection();
        var factory = Factory("codex");
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);

        await orch.HandleLaunchAgentForTest(Cmd(repoPath, "codex", new("g1", tier)));

        await Assert.That(factory.StartCalls).IsEqualTo(1);
        await Assert.That(server.LaunchFailedCalls).IsEmpty();
        await Assert.That(server.ContextSeedReads).IsEqualTo(0);
    }

    [Test, NotInParallel("LocalPermissionBridgeTests")]
    public async Task A_failed_seed_leaves_no_token_and_no_file() {
        using var repoPath = GitRepo.CreateWithCommit();
        var server  = new CaptureServerConnection();
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [Factory("codex")]);
        var bridge = orch.PermissionBridgeForTest;
        await bridge.StartAsync(CancellationToken.None);

        try {
            await orch.HandleLaunchAgentForTest(
                Cmd(repoPath, "codex", new("g1", ContextSeedTiers.NativeInject), [ContextServerWire.ReadLog]));

            await Assert.That(server.LaunchFailedCalls.Single().Reason).StartsWith("context_seed_unavailable:");
            await Assert.That(bridge.ContextTokenCountForTest).IsEqualTo(0);
            await Assert.That(FilesUnder(orch, "context-bridge")).IsEmpty();
            await Assert.That(FilesUnder(orch, "context-mcp")).IsEmpty();
            await Assert.That(orch.GetAgentForTest("seed-1")).IsNull();
        } finally {
            await bridge.DisposeAsync();
        }
    }
}
