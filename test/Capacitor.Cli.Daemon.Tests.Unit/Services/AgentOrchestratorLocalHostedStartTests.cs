using System.Text;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary><c>kcap agent start</c> for a vendor with no terminal: it takes the hosted launch path in the user's own
/// directory, and the terminal hears how the start went.</summary>
[ParallelLimiter<SubprocessLimit>]
public class AgentOrchestratorLocalHostedStartTests : IAsyncDisposable {
    [TempDir] public required TempDir Tmp { get; init; }

    readonly CaptureServerConnection _server = new();

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    AgentOrchestrator Daemon(IHostedAgentRuntimeFactory factory, LaunchConsentGate? consent = null, TimeSpan? serverWait = null) {
        var orch = AgentOrchestratorHarness.BuildOrchestrator(
            _server, new SpyPtyProcessFactory(), AgentOrchestratorHarness.Launcher("claude"),
            allowedRepoPath: Tmp.PathTo("elsewhere"), extraRuntimeFactories: [factory], consentGate: consent);
        if (serverWait is { } wait) orch.LocalStartServerWait = wait;

        return orch;
    }

    static async Task<List<LocalFrame>> StartAsync(
            AgentOrchestrator orch, string cwd, string[] args, string vendor = "kiro", WorkLocation work = WorkLocation.BorrowedCwd,
            bool isPrivate = false, AgentStartTitle? title = null) {
        await using var client = new DuplexTestStream(new MemoryStream(), new MemoryStream());
        await orch.HandleLocalSpawnAsync(FrameCodec.Spawn(vendor, work, isPrivate, cwd, args, 80, 24, title), client, default);

        client.WrittenStream.Position = 0;
        var frames = new List<LocalFrame>();
        while (await FrameCodec.ReadAsync(client.WrittenStream, default) is { } frame) frames.Add(frame);

        return frames;
    }

    static async Task<string> RefusalOf(Task<List<LocalFrame>> start) {
        var frame = await Assert.That(await start).HasSingleItem();
        await Assert.That(frame!.Type).IsEqualTo(FrameType.Error);

        return frame.Text;
    }

    /// <summary>The socket is its owner's, so neither the consent policy nor the allowed repositories apply. The exit that
    /// follows the text ends an older client, which would otherwise stay attached.</summary>
    [Test]
    public async Task A_vendor_without_a_terminal_starts_in_place_and_answers_its_dashboard_link() {
        var cwd     = Tmp.CreateDir("project").Path;
        var factory = new SpyHostedAgentRuntimeFactory("kiro");
        await using var orch = Daemon(factory, AgentOrchestratorHarness.DenyDefaultGate(Tmp.CreateDir("consent")));

        var frames = await StartAsync(orch, cwd, ["fix", "the login"], title: new AgentStartTitle("Login fix", Derived: false));

        await Assert.That(frames.Select(f => f.Type)).IsEquivalentTo([FrameType.Attached, FrameType.Exited]);
        var (id, text) = FrameCodec.Attached(frames[0]);
        await Assert.That(Encoding.UTF8.GetString(text)).Contains(id).And.Contains($"http://127.0.0.1:1/agents/{id}");
        await Assert.That(frames[1].ExitCode).IsEqualTo(0);

        var agent = orch.GetAgentForTest(id)!;
        await Assert.That(agent.Work).IsEqualTo(WorkLocation.BorrowedCwd);
        await Assert.That(factory.LastContext!.Worktree.Path).IsEqualTo(CanonicalPath.Resolve(cwd));
        await Assert.That(factory.LastContext.Prompt).IsEqualTo("fix the login");
        await Assert.That(factory.LastContext.StartedByOwner).IsTrue();
        await Assert.That(_server.AgentRegisteredTitles).IsEquivalentTo([(id, (AgentStartTitle?)new AgentStartTitle("Login fix", Derived: false))]);

        var entry = orch.ResumeLedger!.TryRead(id)!;
        await Assert.That(entry.Launch.Origin).IsEqualTo("local");
        await Assert.That(entry.Launch.ConsentSource).IsNull();
    }

    [Test]
    public async Task A_start_with_no_prompt_waits_for_its_first_message() {
        var factory = new SpyHostedAgentRuntimeFactory("kiro");
        await using var orch = Daemon(factory);

        var frames = await StartAsync(orch, Tmp.CreateDir("project"), []);

        await Assert.That(frames[0].Type).IsEqualTo(FrameType.Attached);
        await Assert.That(factory.LastContext!.Prompt).IsNull();
        await Assert.That(orch.GetAgentForTest(FrameCodec.Attached(frames[0]).agentId)!.ActivityClock.NothingInFlight).IsTrue();
    }

    /// <summary>A prompt is on its way to the agent, so it is not waiting for one.</summary>
    [Test]
    public async Task A_start_with_a_prompt_is_not_waiting() {
        await using var orch = Daemon(new SpyHostedAgentRuntimeFactory("kiro"));

        var frames = await StartAsync(orch, Tmp.CreateDir("project"), ["go"]);

        await Assert.That(orch.GetAgentForTest(FrameCodec.Attached(frames[0]).agentId)!.ActivityClock.AwaitingInput).IsFalse();
    }

    /// <summary>The operating system's own error for a missing program names none.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_failed_spawn_of_a_terminal_vendor_says_when_it_is_not_installed(bool installed) {
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(
            _server, new SpyPtyProcessFactory { SpawnThrow = new InvalidOperationException("CreateProcessW failed: 2") },
            new Dictionary<string, IHostedAgentLauncher> { ["claude"] = new SpyHostedAgentLauncher("claude", cliPath: "claude") { Available = installed } },
            allowedRepoPath: Tmp.PathTo("elsewhere"));

        var refusal = await RefusalOf(StartAsync(orch, Tmp.CreateDir("project"), [], vendor: "claude"));

        await Assert.That(refusal).StartsWith("Launch failed: CreateProcessW failed: 2");
        await Assert.That(refusal.Contains("claude is not installed where this daemon can find it.")).IsEqualTo(!installed);
    }

    [Test]
    public async Task Worktree_starts_in_one_the_daemon_owns() {
        using var repo = GitRepo.CreateWithCommit();
        var factory = new SpyHostedAgentRuntimeFactory("kiro") { RequiresOwnedWorktree = true };
        await using var orch = Daemon(factory);

        var frames = await StartAsync(orch, repo, ["go"], work: WorkLocation.OwnedWorktree);

        await Assert.That(frames[0].Type).IsEqualTo(FrameType.Attached);
        await Assert.That(factory.LastContext!.Work).IsEqualTo(WorkLocation.OwnedWorktree);
        await Assert.That(factory.LastContext.Worktree.Path).IsNotEqualTo(CanonicalPath.Resolve(repo));
    }

    /// <summary>The directory is the user's own: uncommitted work in it outlives a start that fails and an agent that ends.
    /// A linked worktree, because git itself refuses to remove a main one.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task The_users_directory_survives_the_agent(bool startFails) {
        using var repo = GitRepo.CreateWithCommit();
        var cwd   = repo.AddWorktree(Tmp.PathTo("linked"), "side").Path;
        var draft = Path.Combine(cwd, "draft.txt");
        await File.WriteAllTextAsync(draft, "uncommitted");
        var factory = new SpyHostedAgentRuntimeFactory("kiro") { StartThrow = startFails ? new InvalidOperationException("kiro is not signed in") : null };
        await using var orch = Daemon(factory);

        var frames = await StartAsync(orch, cwd, ["go"]);

        if (startFails) {
            await Assert.That(frames.Single().Text).IsEqualTo("Could not start kiro: kiro is not signed in");
            await Assert.That(_server.LaunchFailedCalls).IsEmpty();
        } else {
            var id = FrameCodec.Attached(frames[0]).agentId;
            factory.LastRuntime!.ExitGate.SetResult();
            await WaitHarness.PollUntilAsync(() => orch.GetAgentForTest(id) is null);
        }

        await Assert.That(await File.ReadAllTextAsync(draft)).IsEqualTo("uncommitted");
        await Assert.That(repo.Do("branch", "--list", "side").Text).Contains("side");
        await Assert.That(orch.ActiveAgentCountForTest).IsEqualTo(0);
    }

    [Test]
    public async Task An_unknown_vendor_is_refused_with_the_ones_offered() {
        await using var orch = Daemon(new SpyHostedAgentRuntimeFactory("kiro"));

        await Assert.That(await RefusalOf(StartAsync(orch, Tmp.CreateDir("project"), [], vendor: "kirro")))
            .IsEqualTo("Unknown vendor: kirro. This daemon offers: claude, kiro");
    }

    [Test]
    public async Task A_start_the_runtime_could_not_serve_is_refused_before_it_begins() {
        var cwd     = Tmp.CreateDir("project").Path;
        var factory = new SpyHostedAgentRuntimeFactory("pi") { RequiresOwnedWorktree = true };
        await using var orch = Daemon(factory);

        await Assert.That(await RefusalOf(StartAsync(orch, cwd, ["--model", "x"], "pi", WorkLocation.OwnedWorktree))).Contains("--model");
        await Assert.That(await RefusalOf(StartAsync(orch, cwd, ["go"], "pi", WorkLocation.OwnedWorktree, isPrivate: true))).Contains("--private");
        await Assert.That(await RefusalOf(StartAsync(orch, cwd, ["go"], "pi"))).Contains("--worktree");
        await Assert.That(factory.StartCalls).IsEqualTo(0);
    }

    /// <summary>With no terminal and no server there is nothing to drive the agent from.</summary>
    [Test]
    public async Task A_daemon_that_cannot_reach_its_server_refuses_the_start() {
        _server.Ready = false;
        var factory = new SpyHostedAgentRuntimeFactory("kiro");
        await using var orch = Daemon(factory, serverWait: TimeSpan.Zero);

        await Assert.That(await RefusalOf(StartAsync(orch, Tmp.CreateDir("project"), ["go"]))).Contains("not connected to http://127.0.0.1:1");
        await Assert.That(factory.StartCalls).IsEqualTo(0);
    }

    [Test]
    public async Task An_agent_the_server_refuses_is_stopped_and_the_reason_told() {
        _server.RegistrationResponse = _ => new AgentRegisteredResponse(false, "not_yours");
        await using var orch = Daemon(new SpyHostedAgentRuntimeFactory("kiro"));

        await Assert.That(await RefusalOf(StartAsync(orch, Tmp.CreateDir("project"), ["go"]))).IsEqualTo("Could not start kiro: the server refused it: not_yours");
        await Assert.That(orch.ActiveAgentCountForTest).IsEqualTo(0);
    }

    [Test]
    public async Task A_stop_during_the_start_cancels_it() {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new SpyHostedAgentRuntimeFactory("kiro") { StartGate = new(), OnStart = () => started.TrySetResult() };
        await using var orch = Daemon(factory);

        var start = StartAsync(orch, Tmp.CreateDir("project"), ["go"]);
        await started.Task.WaitAsync(WaitHarness.Bounded);
        using var stop = new MemoryStream();
        await orch.HandleLocalStopV2Async(false, orch.SnapshotPendingForStatus().Single().Id, stop, default);

        await Assert.That(await RefusalOf(start.WaitAsync(WaitHarness.Bounded))).IsEqualTo("Could not start kiro: it was stopped while starting");
    }
}
