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

    static HarnessCommandProbes Probes(Func<string, ResolvedAccount?, IReadOnlyList<HostedAgentCommand>?> list) => new(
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

    /// <summary>The daemon starts an agent in an allowed folder, not one below an allowed repository's root.</summary>
    [Test]
    [Arguments("allowed", "allowed/src", false)]
    [Arguments("repo/src", "repo/src", true)]
    public async Task A_folder_passed_on_is_searched_only_where_a_launch_would_be_allowed(string allowed, string asked, bool searched) {
        using var repo = GitRepo.CreateWithCommit();
        Directory.CreateDirectory(repo.PathTo("allowed", "src"));
        Directory.CreateDirectory(repo.PathTo("repo", "src"));
        await using var orch = Build(allowedRepoPath: repo.PathTo(allowed.Split('/')));

        var found = await orch.QueryFilesAsync(new FilesQueryDto("a", Directory: repo.PathTo(asked.Split('/'))), local: false, CancellationToken.None);

        await Assert.That(found.Refusal is null).IsEqualTo(searched);
    }

    [Test]
    public async Task An_agent_the_daemon_does_not_host_is_unknown() {
        await using var orch = Build();

        var files = await orch.QueryFilesAsync(new FilesQueryDto("a", AgentId: "nobody"), local: true, CancellationToken.None);
        var commands = await orch.QueryCommandsAsync(new CommandsQueryDto("nobody"), local: true, CancellationToken.None);

        await Assert.That(files.Refusal).IsEqualTo(AgentLookupIpc.UnknownAgent);
        await Assert.That(commands.Reason).IsEqualTo(AgentLookupIpc.UnknownAgent);
    }

    /// <summary>A private agent is invisible to the server, so it answers nothing about one even if its id leaks.</summary>
    [Test]
    [Arguments(true, true)]
    [Arguments(false, false)]
    public async Task A_private_agent_is_answered_about_only_here(bool local, bool answered) {
        await using var orch = Build();
        orch.SeedAgentForTest("p1", vendor: "claude", isPrivate: true).Commands = [new HostedAgentCommand("review", null, null)];

        var files = await orch.QueryFilesAsync(new FilesQueryDto("a", AgentId: "p1"), local, CancellationToken.None);
        var commands = await orch.QueryCommandsAsync(new CommandsQueryDto("p1"), local, CancellationToken.None);

        await Assert.That(files.Refusal != AgentLookupIpc.UnknownAgent).IsEqualTo(answered);
        await Assert.That(commands.Reason != AgentLookupIpc.UnknownAgent).IsEqualTo(answered);
    }

    /// <summary>A skill added since the agent started is looked for again without losing what it listed.</summary>
    [Test]
    public async Task A_name_the_agent_did_not_list_is_probed_beside_what_it_did() {
        await using var orch = Build();
        orch.SeedAgentForTest("a1", vendor: "claude").Commands = [new HostedAgentCommand("compact", null, null, BuiltIn: true)];
        orch.CommandProbesForTests = Probes((_, _) => [new HostedAgentCommand("review", null, null), new HostedAgentCommand("compact", "probed", null)]);

        var reply = await orch.QueryCommandsAsync(new CommandsQueryDto("a1", Expected: ["review"]), local: true, CancellationToken.None);

        await Assert.That(reply).IsEquivalentTo(new CommandsQueryReplyDto(
            [new HostedAgentCommand("compact", null, null, BuiltIn: true), new HostedAgentCommand("review", null, null)]));
    }

    [Test]
    public async Task Commands_before_a_start_are_the_coding_tools_in_that_folder() {
        var repo = Tmp.CreateDir("repo");
        await using var orch = Build();
        orch.CommandProbesForTests = Probes((directory, _) => [new HostedAgentCommand($"in {directory}", null, null)]);

        var reply = await orch.QueryCommandsAsync(new CommandsQueryDto(Vendor: "claude", Directory: repo), local: true, CancellationToken.None);

        await Assert.That(reply.Commands.Select(c => c.Name)).IsEquivalentTo([$"in {Tmp.GetResolvedPath("repo")}"]);
        await Assert.That(reply.Reason).IsNull();
    }

    [Test]
    public async Task An_account_this_computer_does_not_hold_is_refused_by_code() {
        var repo = Tmp.CreateDir("repo");
        await using var orch = Build();
        orch.CommandProbesForTests = Probes((_, _) => [new HostedAgentCommand("review", null, null)]);

        var reply = await orch.QueryCommandsAsync(new CommandsQueryDto(Vendor: "gemini", Directory: repo, AccountId: "acct-1"), local: false, CancellationToken.None);

        await Assert.That(reply).IsEquivalentTo(new CommandsQueryReplyDto([], AccountResolution.Unavailable));
    }

    [Test]
    public async Task A_tool_that_lists_nothing_is_not_reported() {
        var repo = Tmp.CreateDir("repo");
        await using var orch = Build();
        orch.CommandProbesForTests = Probes((_, _) => []);

        var reply = await orch.QueryCommandsAsync(new CommandsQueryDto(Vendor: "gemini", Directory: repo), local: true, CancellationToken.None);

        await Assert.That(reply.Reason).IsEqualTo(AgentLookupIpc.NotReported);
    }

    /// <summary>A tool that could not be asked has not said it has no commands.</summary>
    [Test]
    public async Task A_probe_that_failed_says_so_before_a_start_and_for_a_running_agent() {
        var repo = Tmp.CreateDir("repo");
        await using var orch = Build();
        var compact = new HostedAgentCommand("compact", null, null, BuiltIn: true);
        orch.SeedAgentForTest("a1", vendor: "claude").Commands = [compact];
        orch.CommandProbesForTests = Probes((_, _) => null);

        var before = await orch.QueryCommandsAsync(new CommandsQueryDto(Vendor: "claude", Directory: repo), local: true, CancellationToken.None);
        var running = await orch.QueryCommandsAsync(new CommandsQueryDto("a1", Expected: ["review"]), local: true, CancellationToken.None);

        await Assert.That(before).IsEquivalentTo(new CommandsQueryReplyDto([], AgentLookupIpc.ProbeFailed));
        await Assert.That(running).IsEquivalentTo(new CommandsQueryReplyDto([compact], AgentLookupIpc.ProbeFailed));
    }
}
