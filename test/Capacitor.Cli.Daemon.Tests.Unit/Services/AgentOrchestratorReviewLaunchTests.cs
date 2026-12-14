using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Commands;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>A PR review starts on its own: whatever the runtime, the review task reaches it as the
/// first message.</summary>
[ParallelLimiter<SubprocessLimit>]
public class AgentOrchestratorReviewLaunchTests {
    const string AgentId = "review-1";

    [Test]
    [Arguments(null)]
    [Arguments("")]
    public async Task A_review_launch_without_a_prompt_starts_with_the_review_task(string? prompt) {
        await using var f = new Fixture();

        await f.Orch.HandleLaunchAgentForTest(Review(f.Repo.Path, prompt));

        await Assert.That(f.Server.LaunchFailedCalls).IsEmpty();
        await Assert.That(f.Factory.LastContext!.Prompt).IsEqualTo(ReviewLaunchBuilder.TaskPrompt("acme", "widgets", 7));
    }

    [Test]
    public async Task A_prompt_the_server_sent_follows_the_review_task() {
        await using var f = new Fixture();

        await f.Orch.HandleLaunchAgentForTest(Review(f.Repo.Path, "Focus on the retry loop."));

        await Assert.That(f.Factory.LastContext!.Prompt)
            .IsEqualTo($"{ReviewLaunchBuilder.TaskPrompt("acme", "widgets", 7)}\n\nFocus on the retry loop.");
    }

    /// <summary>A PR review takes typed input, so its composer's slash commands pass the gate a launch's do.</summary>
    [Test]
    public async Task A_Claude_review_gates_its_composer_commands() {
        await using var f = new Fixture();

        await f.Orch.HandleLaunchAgentForTest(Review(f.Repo.Path, null) with { Vendor = "claude" });

        await Assert.That(f.Server.LaunchFailedCalls).IsEmpty();
        await Assert.That(f.Orch.GetAgentForTest(AgentId)!.TerminalOnlyCommands).IsNotNull();
    }

    static LaunchAgentCommand Review(string repoPath, string? prompt) =>
        new(AgentId: AgentId, Prompt: prompt, Model: "", Effort: null, RepoPath: repoPath, Tools: null,
            AttachmentIds: null, Vendor: "cursor", Kind: LaunchKind.Review, Review: new ReviewLaunchInfo("acme", "widgets", 7));

    sealed class Fixture : IAsyncDisposable {
        /// <summary>The clone's origin is the PR's GitHub repo, so the origin check is the real one, while
        /// its SSH transport serves the fetch of the PR head from a local upstream.</summary>
        public Fixture() {
            _upstream = GitRepo.CreateWithCommit();
            _upstream.Do("update-ref", "refs/pull/7/head", _upstream.Head);
            _clones = new TempDir();
            Repo    = _upstream.Clone(_clones.PathTo("repo"));
            Repo.Do("remote", "set-url", "origin", "ssh://git@github.com/acme/widgets.git");
            // Run through sh rather than executed directly, which Windows cannot do with a script.
            var transport = _clones.CreateFile("ssh.sh", $"exec git upload-pack '{Unix(_upstream.Path)}'\n");
            Repo.Config("core.sshCommand", $"sh '{Unix(transport)}'");
            Server  = new CaptureServerConnection();
            Factory = new SpyHostedAgentRuntimeFactory("cursor");
            Orch    = AgentOrchestratorHarness.BuildOrchestrator(
                Server, new SpyPtyProcessFactory(new OneChunkThenBlockPtyProcess()), new Dictionary<string, IHostedAgentLauncher> { ["claude"] = new SpyHostedAgentLauncher("claude", cliPath: "spy-claude") },
                allowedRepoPath: Repo.Path, extraRuntimeFactories: [Factory]);
        }

        static string Unix(string path) => path.Replace('\\', '/');

        readonly GitRepo _upstream;
        readonly TempDir _clones;

        public GitRepo                      Repo    { get; }
        public CaptureServerConnection      Server  { get; }
        public SpyHostedAgentRuntimeFactory Factory { get; }
        public AgentOrchestrator            Orch    { get; }

        public async ValueTask DisposeAsync() {
            await Orch.DisposeAsync();
            Repo.Dispose();
            _clones.Dispose();
            _upstream.Dispose();
        }
    }
}
