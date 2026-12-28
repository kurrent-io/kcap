using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// A launch that starts a session carries the server's kcap id, or mints one when an older server sends none; a launch
/// that reopens a session it was not handed the id of names none, and leaves the listing to supply it.
[ParallelLimiter<SubprocessLimit>]
public class AgentOrchestratorKcapSessionIdTests {
    static async Task<string?> RegisteredIdAsync(string agentId, string? kcapSessionId, string? resumeSessionId = null) {
        using var repoPath = GitRepo.CreateWithCommit();
        var server = new CaptureServerConnection();
        var claude = new SpyHostedAgentRuntimeFactory("claude") { EmitsTerminalOutput = false, SupportsUnattended = true };

        await using (var orch = AgentOrchestratorHarness.BuildOrchestrator(
            server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(), extraRuntimeFactories: [claude])) {
            await orch.HandleLaunchAgentForTest(new LaunchAgentCommand(
                AgentId: agentId, Prompt: "fix the login redirect", Model: "default", Effort: null, RepoPath: repoPath,
                Tools: null, AttachmentIds: null, Vendor: "claude", ResumeSessionId: resumeSessionId, KcapSessionId: kcapSessionId));
        }

        return server.AgentRegisteredKcapSessionIds.First(r => r.AgentId == agentId).KcapSessionId;
    }

    [Test]
    public async Task A_launch_registers_the_id_the_server_sent() =>
        await Assert.That(await RegisteredIdAsync("agent-sent", "0193a8c4-5e1d-7c2a-9b3f-4d6e8a1c2b3d")).IsEqualTo("0193a8c4-5e1d-7c2a-9b3f-4d6e8a1c2b3d");

    [Test]
    public async Task A_launch_from_an_older_server_mints_one() =>
        await Assert.That(Guid.Parse((await RegisteredIdAsync("agent-minted", null))!).Version).IsEqualTo(7);

    [Test]
    public async Task A_resume_without_an_id_names_none() =>
        await Assert.That(await RegisteredIdAsync("agent-resumed", null, resumeSessionId: "8bc7255f-2453-4efd-a733-0af4b6ae9f20")).IsNull();
}
