using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>The daemon answers which commands an agent has and which files a message can mention, for its own computer
/// and for a question the server passes on. Only its own computer, or the server on behalf of someone the owner trusts,
/// reaches past the agent's folder.</summary>
public class AgentOrchestratorLookupTests {
    [TempDir] public required TempDir Tmp { get; init; }

    static AgentOrchestrator Build(string? allowedRepoPath = null) =>
        AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(new OneChunkThenBlockPtyProcess()),
            new Dictionary<string, IHostedAgentLauncher>(), allowedRepoPath);

    static HarnessCommandProbes Probes(Func<string, ResolvedAccount?, IReadOnlyList<HostedAgentCommand>> list) => new(
        new Dictionary<HarnessId, HarnessCommandProbes.Probe> { [HarnessId.Claude] = (directory, account, _) => Task.FromResult(list(directory, account)) },
        CancellationToken.None);

    [Test]
    [Arguments(true, false, true)]
    [Arguments(false, true, true)]
    [Arguments(false, false, false)]
    public async Task A_folder_outside_the_agents_is_searched_only_here_or_for_someone_trusted(bool local, bool outside, bool listed) {
        var repo = Tmp.CreateDir("repo");
        File.WriteAllText(Path.Combine(Tmp.Path, "notes.md"), "");
        await using var orch = Build();

        var found = await orch.QueryFilesAsync(new FilesQueryDto("../", Directory: repo, Outside: outside), local, CancellationToken.None);

        await Assert.That(found.Refusal is null).IsEqualTo(listed);
        await Assert.That(found.Paths.Contains("../notes.md")).IsEqualTo(listed);
    }

    [Test]
    public async Task A_folder_passed_on_by_the_server_is_one_an_agent_could_start_in_here() {
        var allowed = Tmp.CreateDir("allowed");
        var other = Tmp.CreateDir("other");
        await using var orch = Build(allowedRepoPath: allowed);

        var refused = await orch.QueryFilesAsync(new FilesQueryDto("a", Directory: other), local: false, CancellationToken.None);
        var here = await orch.QueryFilesAsync(new FilesQueryDto("a", Directory: other), local: true, CancellationToken.None);

        await Assert.That(refused.Refusal).IsEqualTo(AgentLookupIpc.FolderRefused);
        await Assert.That(here.Refusal).IsNull();
    }

    [Test]
    public async Task An_agent_the_daemon_does_not_host_is_unknown() {
        await using var orch = Build();

        var files = await orch.QueryFilesAsync(new FilesQueryDto("a", AgentId: "nobody"), local: true, CancellationToken.None);
        var commands = await orch.QueryCommandsAsync(new CommandsQueryDto("nobody"), local: true, CancellationToken.None);

        await Assert.That(files.Refusal).IsEqualTo(AgentLookupIpc.UnknownAgent);
        await Assert.That(commands.Reason).IsEqualTo(AgentLookupIpc.UnknownAgent);
    }

    [Test]
    public async Task Commands_before_a_start_are_the_coding_tools_in_that_folder() {
        var repo = Tmp.CreateDir("repo");
        await using var orch = Build();
        orch.CommandProbesForTests = Probes((directory, _) => [new HostedAgentCommand($"in {directory}", null, null)]);

        var reply = await orch.QueryCommandsAsync(new CommandsQueryDto(Vendor: "claude", Directory: repo), local: true, CancellationToken.None);

        await Assert.That(reply.Commands.Select(c => c.Name)).IsEquivalentTo([$"in {repo}"]);
        await Assert.That(reply.Reason).IsNull();
    }

    [Test]
    public async Task A_tool_that_lists_nothing_is_not_reported() {
        var repo = Tmp.CreateDir("repo");
        await using var orch = Build();
        orch.CommandProbesForTests = Probes((_, _) => []);

        var reply = await orch.QueryCommandsAsync(new CommandsQueryDto(Vendor: "gemini", Directory: repo), local: true, CancellationToken.None);

        await Assert.That(reply.Reason).IsEqualTo(AgentLookupIpc.NotReported);
    }
}
