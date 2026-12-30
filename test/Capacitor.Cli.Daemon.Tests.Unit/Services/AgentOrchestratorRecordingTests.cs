using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Pty;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Recording.History;
using Capacitor.Cli.Sqlite.History;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>Where the daemon's recorder meets a launch: the claim has to beat the process's first hook, a launch that
/// never ran gives it back, an agent's end follows its tail, and with the flag off a launch is exactly what it was.</summary>
[ParallelLimiter<SubprocessLimit>]
public class AgentOrchestratorRecordingTests {
    const string AgentId = "agent-1";
    const string Resumed = "01234567-89ab-cdef-0123-456789abcdef";

    [TempDir] public required TempDir Tmp { get; init; }

    sealed class StartingFactory(Action<RuntimeStartContext>? starting = null) : IHostedAgentRuntimeFactory {
        public string CliPath            => "unused";
        public string Vendor             => "claude";
        public bool   SupportsUnattended => false;
        public bool   Fails              { get; init; }

        public RuntimeStartContext?    Context { get; private set; }
        public FakeHostedAgentRuntime? Runtime { get; private set; }

        public bool IsAvailable() => true;

        public Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) {
            Context = ctx;
            starting?.Invoke(ctx);
            if (Fails) throw new InvalidOperationException("The agent would not start.");

            Runtime = new FakeHostedAgentRuntime(Vendor, emitsTerminalOutput: true) { ExitCode = 0 };

            return Task.FromResult(new HostedRuntimeStart(Runtime, McpConfigPath: null, Transcript: null));
        }
    }

    sealed class Fixture : IAsyncDisposable {
        public Fixture(
                TempDir tmp, StartingFactory factory, bool on = true, bool? serverRecords = true,
                Action<ConfigRoot>? profile = null, IPtyProcessFactory? pty = null, string? localSession = null, string? daemonProfile = null) {
            Checkout  = tmp.CreateDir("checkout");
            Factory   = factory;
            Server    = new CaptureServerConnection();
            Transport = new FakeRecorderTransport { IsConnected = true };
            Orch = AgentOrchestratorHarness.BuildOrchestrator(
                Server, pty ?? new SpyPtyProcessFactory(),
                new Dictionary<string, IHostedAgentLauncher> { ["claude"] = new SpyHostedAgentLauncher("claude", "spy-claude") { PassthroughSessionId = localSession } },
                allowedRepoPath: Checkout, extraRuntimeFactories: [factory],
                configure: c => {
                    c.RecordHostedClaude = on;
                    profile?.Invoke(c.ConfigRoot);
                    if (daemonProfile is not null) c.Profiles = Resolutions.Of(new Profile(), daemonProfile);
                },
                recorder: config => {
                    Config = config;
                    if (serverRecords is { } answer) Probe.Report(answer);

                    return Recorder = new DaemonRecorder(
                        config, new CapacitorServer(config.ServerUrl, config.ConfigRoot, Resolutions.None(config.ConfigRoot)), Probe,
                        () => {
                            Connections++;

                            return Transport;
                        },
                        (_, _, _, _) => new FakeRecorderHousekeeping(), TimeProvider.System, NullLogger<DaemonRecorder>.Instance);
                });
        }

        public DaemonRecorder Recorder { get; private set; } = null!;

        public string Checkout { get; }
        public StartingFactory Factory { get; }
        public CaptureServerConnection Server { get; }
        public FakeRecorderTransport Transport { get; }
        public AgentOrchestrator Orch { get; }
        public DaemonConfig Config { get; private set; } = null!;
        public int Connections { get; private set; }
        public RecordingProbe Probe { get; } = new();

        public RecorderClaims Claims => new(WatcherPaths.FromEnvironment(Config.ConfigRoot).Directory, TimeProvider.System);

        string ClaimsDirectory => WatcherPaths.FromEnvironment(Config.ConfigRoot).Directory;

        const string LeftSession = "fedcba9876543210fedcba9876543210";

        RecordedSourceList List => new(Config.Store.StateDirectory(Config.Name), NullLogger.Instance);

        public IReadOnlyList<RecordedSource> ListedSources => List.Load();

        public bool MarkedForImport => new TranscriptSpool(Config.ConfigRoot, TimeProvider.System, Config.ServerUrl).NeedsImport(LeftSession);

        /// <summary>What a hard-killed daemon leaves of a session in <paramref name="cwd"/>, whose agent isn't coming back.</summary>
        public void LeaveBehind(string cwd) {
            List.TryAdd(new RecordedSource("gone", LeftSession, null, Path.Combine(cwd, "left.jsonl"), "claude", cwd, false));
            Directory.CreateDirectory(ClaimsDirectory);
            Claims.TryTake(LeftSession, Config.Name, isHosted: true);
        }

        public string Projects => new ClaudePaths(Config.Home, null).Projects;

        /// <summary>Where Claude keeps a session of the launched agent, or that session's subagent.</summary>
        public string TranscriptOf(string session, string? subagent) {
            var parent = Path.Combine(new ClaudePaths(Config.Home, null).ProjectDir(Factory.Context?.Worktree.Path ?? Checkout), $"{session}.jsonl");

            return subagent is null ? parent : ClaudeSubagentFiles.TranscriptPath(parent, subagent);
        }

        /// <summary>A directory under the projects that is a link to <paramref name="target"/>.</summary>
        public string Link(string name, string target) {
            Directory.CreateDirectory(Projects);

            return Directory.CreateSymbolicLink(Path.Combine(Projects, name), target).FullName;
        }

        public string[] ClaimFiles => Directory.Exists(ClaimsDirectory) ? Directory.GetFiles(ClaimsDirectory, "*.claim") : [];

        public string LaunchedSession => SessionIds.Canonical(Factory.Context!.PinnedSessionId)!;

        /// <summary>The launched session's own transcript, as the recorder keys it.</summary>
        public RecordingSource LaunchedSource =>
            new(LaunchedSession, null, TranscriptOf(LaunchedSession, null), "claude", Factory.Context!.Worktree.Path);

        public string[] InputLogFiles {
            get {
                var logs = Path.Combine(Config.Store.StateDirectory(Config.Name), "input-logs");

                return Directory.Exists(logs) ? Directory.GetFiles(logs) : [];
            }
        }

        public LaunchAgentCommand Launch(string? resumeSession = null) =>
            new(AgentId: AgentId, Prompt: "do work", Model: "", Effort: null, RepoPath: Checkout, Tools: null, AttachmentIds: null, Vendor: "claude") {
                ResumeSessionId = resumeSession,
            };

        public async ValueTask DisposeAsync() => await Orch.DisposeAsync();
    }

    /// <summary>What the capture gate reads: the launch itself is a person's, in a checkout the list doesn't name.</summary>
    static void ScopedProfile(ConfigRoot root) =>
        File.WriteAllText(root.Path("config.json"), """
            {
              "version": 2,
              "active_profile": "default",
              "profiles": { "default": { "excluded_paths": ["/nowhere/at/all"] } },
              "profile_bindings": {}
            }
            """);

    static void UnreadableProfile(ConfigRoot root) => File.WriteAllText(root.Path("config.json"), "{ not json");

    /// <summary>A hosted hook runs on <c>KCAP_URL</c>, which selects no profile, so its gate reads the active one. The
    /// daemon reads its own, which a service unit pins, and here that one has no lists.</summary>
    static void ScopedActiveProfile(ConfigRoot root) =>
        File.WriteAllText(root.Path("config.json"), """
            {
              "version": 2,
              "active_profile": "personal",
              "profiles": { "work": {}, "personal": { "excluded_paths": ["/nowhere/at/all"] } },
              "profile_bindings": {}
            }
            """);

    /// <summary>A daemon on the <c>work</c> profile, under an active profile that excludes <paramref name="path"/>.</summary>
    static Action<ConfigRoot> ActiveExcluding(string path) => root =>
        File.WriteAllText(root.Path("config.json"), $$"""
            {
              "version": 2,
              "active_profile": "personal",
              "profiles": { "work": {}, "personal": { "excluded_paths": ["{{path.Replace("\\", "/")}}"] } },
              "profile_bindings": {}
            }
            """);

    /// <summary>A list that excludes the checkout a source left behind ran in.</summary>
    static Action<ConfigRoot> Excluding(string path) => Lists("excluded_paths", path);

    /// <summary>The active profile, with <paramref name="entries"/> its only list.</summary>
    static Action<ConfigRoot> Lists(string list, params string[] entries) => root =>
        File.WriteAllText(root.Path("config.json"), $$"""
            {
              "version": 2,
              "active_profile": "default",
              "profiles": { "default": { "{{list}}": [{{string.Join(", ", entries.Select(entry => $"\"{entry.Replace("\\", "/")}\""))}}] } },
              "profile_bindings": {}
            }
            """);

    /// <summary>The checkout as a repository whose origin is <paramref name="origin"/>, ahead of the fixture that uses it.</summary>
    static GitRepo Repository(TempDir tmp, string origin) {
        var repo = GitRepo.InitIn(tmp.CreateDir("checkout"));
        repo.CreateFile("README.md", "widgets");
        repo.CommitAll("initial");
        repo.AddRemote(origin);

        return repo;
    }

    /// <summary>An origin only git can place: the config's spelling names no owner, and git rewrites it to one that does.
    /// The hook's detection asks git, and falls back to the config when git gives nothing.</summary>
    static GitRepo RewrittenRepository(TempDir tmp) {
        var repo = Repository(tmp, "gh:acme/widgets");
        repo.Config("url.git@github.com:.insteadOf", "gh:");

        return repo;
    }

    /// <summary>A resume names the session ahead of its process, so nothing but this keeps it from recording again.</summary>
    [Test]
    public async Task A_disabled_session_is_not_claimed_at_launch() {
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: root => DisabledSessions.Mark(SessionIds.Canonical(Resumed)!, root));

        await f.Orch.HandleLaunchAgentForTest(f.Launch(Resumed));

        await Assert.That(f.ClaimFiles).IsEmpty();
        await Assert.That(f.ListedSources).IsEmpty();
        await Assert.That(f.Connections).IsEqualTo(0);
    }

    /// <summary>A hook past its own check when the person disabled the session still asks, and a watcher is the next thing
    /// it would start, which is why its spawn reads the marker too.</summary>
    [Test]
    public async Task A_disabled_session_is_not_taken_from_a_hook() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        await f.Orch.HandleLaunchAgentForTest(f.Launch());
        DisabledSessions.Mark(Moved, f.Config.ConfigRoot);

        var reply = await HandOverAsync(f, Handed(f));

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.Refused);
        await Assert.That(f.Claims.Read($"{Moved}-sub-1")).IsEqualTo(RecorderClaimState.None);
        await Assert.That(f.ListedSources.Select(source => source.SessionId)).DoesNotContain(Moved);
    }

    sealed class CountingTitles : ITitleServerPort {
        int _calls, _pushes;

        public int Calls => Volatile.Read(ref _calls);

        public int Pushes => Volatile.Read(ref _pushes);

        public Action? OnRead { get; set; }

        public Task<string?> GetTitleAsync(string sessionId, CancellationToken ct) {
            Interlocked.Increment(ref _calls);
            OnRead?.Invoke();

            return Task.FromResult<string?>(null);
        }

        public Task<HarnessTitleOutcome> PushTitleAsync(string sessionId, HarnessTitlePost post, CancellationToken ct) {
            Interlocked.Increment(ref _calls);
            Interlocked.Increment(ref _pushes);

            return Task.FromResult(HarnessTitleOutcome.Posted);
        }

        public Task<TitleRenameOutcome> RenameAsync(string sessionId, string title, CancellationToken ct) {
            Interlocked.Increment(ref _calls);

            return Task.FromResult(new TitleRenameOutcome(true, title, null));
        }
    }

    /// <summary>The loop runs on the main hub and over HTTP, apart from any recorder, for every live agent. With the session
    /// deleted its title read comes back empty, which reads as a server that never titled it, and the next tick would
    /// generate one and send it. A disabled session gets what a private agent gets: the local lanes and nothing else.</summary>
    [Test]
    public async Task A_disabled_sessions_title_loop_reaches_no_server() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        var titles = new CountingTitles();
        f.Orch.TitleServerForTest = titles;
        var agent = f.Orch.SeedAgentForTest("titled");
        agent.SessionId = Own;

        await Assert.That(f.Orch.SnapshotAgentsForTitles().Single(view => view.Id == agent.Id).SessionId).IsEqualTo(Own);

        DisabledSessions.Mark(Own, f.Config.ConfigRoot);

        await Assert.That(f.Orch.SnapshotAgentsForTitles().Single(view => view.Id == agent.Id).SessionId).IsNull();

        await f.Orch.PublishTitleLoopForTest().TickAsync(CancellationToken.None);

        await Assert.That(titles.Calls).IsEqualTo(0);
    }

    /// <summary>A tick works from one snapshot of its agents, so a person can disable a session between that and the push.
    /// The control is what proves this tick would have pushed.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_title_tick_under_way_pushes_nothing_after_a_disable(bool disabled) {
        await using var f = new Fixture(Tmp, new StartingFactory());
        var titles = new CountingTitles();
        f.Orch.TitleServerForTest = titles;
        var agent = f.Orch.SeedAgentForTest("titled", vendor: "claude");
        agent.SessionId      = Own;
        agent.TranscriptPath = Tmp.CreateFile("titled.jsonl", """{"type":"custom-title","customTitle":"Mine","sessionId":"s"}""" + "\n");
        if (disabled) titles.OnRead = () => DisabledSessions.Mark(Own, f.Config.ConfigRoot);

        await f.Orch.PublishTitleLoopForTest().TickAsync(CancellationToken.None);

        await Assert.That(titles.Pushes).IsEqualTo(disabled ? 0 : 1);
    }

    /// <summary>A generated title comes a model run after the tick's snapshot.</summary>
    [Test]
    public async Task A_title_generated_ahead_of_a_disable_is_not_sent() {
        await using var f = new Fixture(Tmp, new StartingFactory());

        await Assert.That(await f.Orch.PostGeneratedTitleAsync(Own, "Before", CancellationToken.None)).IsTrue();

        DisabledSessions.Mark(Own, f.Config.ConfigRoot);

        await Assert.That(await f.Orch.PostGeneratedTitleAsync(Own, "After", CancellationToken.None)).IsFalse();
        await Assert.That(f.Server.UpdatedTitles).IsEquivalentTo(new[] { "Before" });
    }

    /// <summary>The server finds an agent's session through its run stream, which a deletion leaves, and writes the end to
    /// the session's stream with no deletion guard: this call would bring the deleted stream back.</summary>
    [Test]
    public async Task A_disabled_sessions_agent_ends_with_no_session_end_on_the_server() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        await f.Orch.HandleLaunchAgentForTest(f.Launch());
        await WaitHarness.PollUntilAsync(() => f.Transport.Connects == 1);
        DisabledSessions.Mark(SessionIds.Canonical(f.Factory.Context!.PinnedSessionId)!, f.Config.ConfigRoot);

        f.Factory.Runtime!.ExitGate.SetResult();
        await WaitHarness.PollUntilAsync(() => f.Orch.SnapshotAgentsForTitles().Count == 0);

        await Assert.That(f.Server.EndSessionReasons).IsEmpty();
    }

    /// <summary>A session the daemon records gets a log its runtime writes and its recorder stamps from. One it doesn't
    /// record gets neither, so nothing changes while recording is off</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Only_a_recorded_launch_gets_an_input_log(bool recording) {
        await using var f = new Fixture(Tmp, new StartingFactory(), on: recording);
        await f.Orch.HandleLaunchAgentForTest(f.Launch());
        if (recording) await WaitHarness.PollUntilAsync(() => f.Transport.Connects == 1);

        var session = SessionIds.Canonical(f.Factory.Context!.PinnedSessionId)!;
        var logs    = Path.Combine(f.Config.Store.StateDirectory(f.Config.Name), "input-logs");
        var source  = new RecordingSource(session, null, f.TranscriptOf(session, null), "claude", f.Factory.Context.Worktree.Path);

        await Assert.That(f.Factory.Context.InputLog is not null).IsEqualTo(recording);
        await Assert.That(Directory.Exists(logs) && Directory.GetFiles(logs).Length > 0).IsEqualTo(recording);
        await Assert.That(f.Recorder.StamperFor(source) is InputLogStamper).IsEqualTo(recording);
    }

    [Test]
    public async Task A_launch_hands_its_runtime_the_dispatch_the_server_minted_for_its_prompt() {
        var minted = Guid.Parse("a0000000-0000-4000-8000-000000000001");
        await using var f = new Fixture(Tmp, new StartingFactory());

        await f.Orch.HandleLaunchAgentForTest(f.Launch() with { LaunchDispatchId = minted });

        await Assert.That(f.Factory.Context!.LaunchDispatchId).IsEqualTo(minted);
    }

    static DisableSessionAckDto AckOf(LocalFrame reply) => JsonSerializer.Deserialize(reply.Text, RecordingIpcJsonContext.Default.DisableSessionAckDto)!;

    /// <summary>A PTY agent's mirror isn't recording and stays up, so the answer says so, and only for an agent still
    /// running this session. A private agent has no mirror, and one that has exited has stopped sending.</summary>
    [Test]
    public async Task The_disable_frame_says_when_a_pty_agent_keeps_sending() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        var pty   = new ScriptedPtyProcess();
        var agent = f.Orch.SeedAgentForTest("live", pty: pty);
        agent.SessionId = Own;
        var loop = f.Orch.ReadAgentOutputForTest(agent);
        await WaitHarness.PollUntilAsync(() => agent.CloudSink is not null);

        var live  = AckOf(await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(Own, stream, CancellationToken.None)));
        var other = AckOf(await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(Resumed, stream, CancellationToken.None)));

        pty.Exit();
        await loop.WithinDeadlineAsync("the read loop");

        var ended = AckOf(await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(Own, stream, CancellationToken.None)));

        await Assert.That(live.AgentLive).IsTrue();
        await Assert.That(other.AgentLive).IsFalse();
        await Assert.That(ended.AgentLive).IsFalse();
    }

    /// <summary>An ACP agent has no terminal: its transcript goes through a forwarder no disable stops, and the answer has
    /// to cover it. Its session is known only to its runtime.</summary>
    [Test]
    public async Task The_disable_frame_says_when_an_acp_agent_keeps_sending() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        var agent = f.Orch.SeedAgentForTest("acp", runtime: new FakeAcpRuntime { AcpSessionId = Own });
        AgentOrchestratorHarness.BindTranscript(agent);

        var live  = AckOf(await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(Own, stream, CancellationToken.None)));
        var other = AckOf(await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(Resumed, stream, CancellationToken.None)));

        await Assert.That(live.AgentLive).IsTrue();
        await Assert.That(other.AgentLive).IsFalse();
    }

    /// <summary>The forwarder appears once the server has bound the transcript, and what the agent has done by then goes
    /// out with it, so an agent still binding is about to send.</summary>
    [Test]
    public async Task An_acp_agent_not_bound_yet_counts_as_sending() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        f.Orch.SeedAgentForTest("acp", runtime: new FakeAcpRuntime { AcpSessionId = Own });

        var ack = AckOf(await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(Own, stream, CancellationToken.None)));

        await Assert.That(ack.AgentLive).IsTrue();
    }

    /// <summary>Its teardown has begun, so nothing more is coming that a person could stop it for.</summary>
    [Test]
    public async Task An_acp_agent_being_torn_down_is_not_said_to_be_live() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        var agent = f.Orch.SeedAgentForTest("acp", runtime: new FakeAcpRuntime { AcpSessionId = Own });
        AgentOrchestratorHarness.BindTranscript(agent);
        agent.CleanupStarted = 1;

        var ack = AckOf(await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(Own, stream, CancellationToken.None)));

        await Assert.That(ack.AgentLive).IsFalse();
    }

    [Test]
    public async Task A_private_acp_agent_has_nothing_to_mention() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        f.Orch.SeedAgentForTest("acp", isPrivate: true, runtime: new FakeAcpRuntime { AcpSessionId = Own });

        var ack = AckOf(await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(Own, stream, CancellationToken.None)));

        await Assert.That(ack.AgentLive).IsFalse();
    }

    [Test]
    public async Task A_private_agent_has_nothing_to_mention() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        var pty   = new ScriptedPtyProcess();
        var agent = f.Orch.SeedAgentForTest("private", isPrivate: true, pty: pty);
        agent.SessionId = Own;
        var loop = f.Orch.ReadAgentOutputForTest(agent);

        var ack = AckOf(await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(Own, stream, CancellationToken.None)));

        pty.Exit();
        await loop.WithinDeadlineAsync("the read loop");

        await Assert.That(ack.AgentLive).IsFalse();
    }

    /// <summary>With recording off a hosted session sits on a watcher and no claim exists, which is most hosted sessions.
    /// The mirror runs all the same, so the answer can't turn on this daemon holding anything.</summary>
    [Test]
    public async Task A_live_agent_is_said_with_recording_off() {
        await using var f = new Fixture(Tmp, new StartingFactory(), on: false);
        var pty   = new ScriptedPtyProcess();
        var agent = f.Orch.SeedAgentForTest("live", pty: pty);
        agent.SessionId = Own;
        var loop = f.Orch.ReadAgentOutputForTest(agent);
        await WaitHarness.PollUntilAsync(() => agent.CloudSink is not null);

        var ack = AckOf(await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(Own, stream, CancellationToken.None)));

        pty.Exit();
        await loop.WithinDeadlineAsync("the read loop");

        await Assert.That(ack).IsEqualTo(new DisableSessionAckDto(RecordingIpc.NotHeld, true, f.Config.ServerUrl));
    }

    /// <summary>After a clear the agent runs a session it never launched with, which only its hook's hand-over tells this
    /// daemon. Both what the command is told and the end the agent's exit would send turn on knowing it.</summary>
    [Test]
    public async Task A_session_the_agent_moved_to_is_answered_for_and_gets_no_end() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        await f.Orch.HandleLaunchAgentForTest(f.Launch());
        var agent = f.Orch.GetAgentForTest(AgentId)!;
        await WaitHarness.PollUntilAsync(() => agent.CloudSink is not null);

        await Assert.That((await HandOverAsync(f, Handed(f, subagent: null))).Text).IsEqualTo(RecordingIpc.Recording);

        var ack = AckOf(await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(Moved, stream, CancellationToken.None)));
        f.Factory.Runtime!.ExitGate.SetResult();
        await WaitHarness.PollUntilAsync(() => f.Orch.SnapshotAgentsForTitles().Count == 0);

        await Assert.That(ack.AgentLive).IsTrue();
        await Assert.That(f.Server.EndSessionReasons).IsEmpty();
    }

    /// <summary>A daemon of another config directory reads its own markers, and a restart would otherwise pick up what it
    /// was just told to stop.</summary>
    [Test]
    public async Task The_disable_frame_marks_the_session_where_this_daemon_reads_it() {
        await using var f = new Fixture(Tmp, new StartingFactory());

        await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(Moved, stream, CancellationToken.None));

        await Assert.That(DisabledSessions.IsDisabledByPerson(Moved, f.Config.ConfigRoot)).IsTrue();
    }

    /// <summary>This daemon's agents' hooks read that marker, so without it they can record the session again, and a
    /// command told the stop worked would call the deletion final.</summary>
    [Test]
    public async Task The_disable_frame_says_when_the_session_could_not_be_marked() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        await File.WriteAllTextAsync(f.Config.ConfigRoot.Path("disabled"), "in the way of the directory");

        var ack = AckOf(await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(Moved, stream, CancellationToken.None)));

        await Assert.That(ack.MarkFailed).IsTrue();
    }

    /// <summary>The command deletes under its own config directory, which this daemon needn't share.</summary>
    [Test]
    public async Task The_disable_frame_deletes_the_history_this_daemon_keeps() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        var identity = new HistoryIdentity("default", f.Config.ServerUrl, "GitHubApp:1");
        var path     = Tmp.CreateFile("kept.jsonl", $$$$"""{"type":"user","uuid":"{{{{Guid.NewGuid()}}}}","timestamp":"2026-09-04T10:00:00Z","message":{"role":"user","content":"keep this"}}""" + "\n");
        using var history = new LocalHistory(f.Config.ConfigRoot, () => Task.FromResult<HistoryIdentity?>(identity), new(f.Config.Store), file => new SqliteSessionHistory(file, TimeProvider.System));
        using var stop    = new CancellationTokenSource();
        var keeping = history.KeepAsync(
            new RecordingSource(Moved, null, path, "claude", null), new NoStamps(), TimeProvider.System,
            new CapacitorServer(f.Config.ServerUrl, f.Config.ConfigRoot, Resolutions.None(f.Config.ConfigRoot)), _ => { }, () => true, stop.Token);
        var store = new SqliteSessionHistory(new HistoryLocation(f.Config.ConfigRoot).Database(identity), TimeProvider.System);
        using var disposing = store as IDisposable;
        await WaitHarness.PollUntilAsync(async () => await store.ReadAsync(Moved, 0, CancellationToken.None).AnyAsync(), "history to be kept");

        var ack = AckOf(await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(Moved, stream, CancellationToken.None)));
        await stop.CancelAsync();
        await keeping;

        await Assert.That(ack.HistoryLeft).IsFalse();
        await Assert.That(await store.ReadAsync(Moved, 0, CancellationToken.None).AnyAsync()).IsFalse();
    }

    [Test]
    public async Task The_disable_frame_says_when_history_could_not_be_deleted() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        var database = new HistoryLocation(f.Config.ConfigRoot).Database(new("default", f.Config.ServerUrl, "GitHubApp:1"));
        Directory.CreateDirectory(Path.GetDirectoryName(database)!);
        await File.WriteAllTextAsync(database, new string('x', 8192));

        var ack = AckOf(await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(Moved, stream, CancellationToken.None)));

        await Assert.That(ack.HistoryLeft).IsTrue();
    }

    /// <summary>The command stops waiting before a slow deletion ends, and then could not tell that the recording stopped.</summary>
    [Test]
    public async Task The_disable_frame_is_answered_while_the_history_is_still_being_deleted() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        var reports = new HistoryLocation(f.Config.ConfigRoot).BlockedDirectory;
        var report  = Path.Combine(reports, "claude.json");
        Directory.CreateDirectory(reports);
        await File.WriteAllTextAsync(report, $$"""{"vendor":"claude","session_id":"{{Moved}}","agent_id":"","reason":"StorageFull","detail":"","since":"2026-09-04T10:00:00Z"}""");

        DisableSessionAckDto ack;

        using (f.Config.ConfigRoot.AcquireLock("history-blocked"))
            ack = AckOf(await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(Moved, stream, CancellationToken.None)));

        await Assert.That(ack.HistoryLeft).IsTrue();
        await WaitHarness.PollUntilAsync(() => !File.Exists(report));
    }

    /// <summary>A daemon can exit before a deletion it started is over, and the person was only told that some may be
    /// left.</summary>
    [Test]
    public async Task A_history_deletion_cut_short_is_finished_at_the_next_boot() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        var reports = new HistoryLocation(f.Config.ConfigRoot).BlockedDirectory;
        var report  = Path.Combine(reports, "claude.json");
        var store   = new HistoryLocation(f.Config.ConfigRoot).Database(new("default", f.Config.ServerUrl, "GitHubApp:1"));
        Directory.CreateDirectory(reports);
        await File.WriteAllTextAsync(report, $$"""{"vendor":"claude","session_id":"{{Moved}}","agent_id":"","reason":"StorageFull","detail":"","since":"2026-09-04T10:00:00Z"}""");
        Directory.CreateDirectory(Path.GetDirectoryName(store)!);
        await File.WriteAllTextAsync(store, "");

        // Stands for the exit: nothing after the store is reached.
        await Assert.That(async () => await LocalHistory.DeleteAsync(f.Config.ConfigRoot, Moved, _ => throw new OperationCanceledException(), CancellationToken.None))
            .Throws<OperationCanceledException>();
        await Assert.That(File.Exists(report)).IsTrue();

        await f.Orch.ResumeOnBootAsync(CancellationToken.None).WithinDeadlineAsync("the boot");

        await WaitHarness.PollUntilAsync(() => !File.Exists(report));
    }

    /// <summary>Stopping the recording comes first and can take seconds, and an exit within them must not lose the deletion.</summary>
    [Test]
    public async Task A_disable_is_noted_for_the_next_boot_before_the_recording_has_stopped() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        var location = new HistoryLocation(f.Config.ConfigRoot);
        Directory.CreateDirectory(location.Root);
        var transcript = Tmp.CreateFile("moved.jsonl", "");
        await f.Recorder.TryRecordAsync(new RecordedSource("live", Moved, null, transcript, "claude", null, SkipTitle: false), CancellationToken.None);
        f.Transport.SilenceAnswer = new TaskCompletionSource<bool>().Task;
        using var cut = new CancellationTokenSource();
        await cut.CancelAsync();

        await Assert.That(async () => await f.Orch.HandleLocalDisableSessionAsync(Moved, Stream.Null, cut.Token)).Throws<OperationCanceledException>();

        await Assert.That(File.Exists(Path.Combine(location.DeletingDirectory, SessionIds.Canonical(Moved)!))).IsTrue();
    }

    [Test]
    public async Task The_disable_frame_marks_an_opencode_session() {
        await using var f = new Fixture(Tmp, new StartingFactory());

        await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync("ses_1f0c2a9b7ffeQx3LkPzR8vTnWm", stream, CancellationToken.None));

        await Assert.That(DisabledSessions.IsDisabledByPerson("ses_1f0c2a9b7ffeQx3LkPzR8vTnWm", f.Config.ConfigRoot)).IsTrue();
    }

    /// <summary>The frame comes from any local process, and an id that isn't a session would put the marker's file
    /// wherever it pointed.</summary>
    [Test]
    [Arguments("../escaped")]
    [Arguments("absolute")]
    public async Task The_disable_frame_marks_nothing_for_an_id_that_is_not_a_session(string id) {
        await using var f = new Fixture(Tmp, new StartingFactory());
        var target = id == "absolute" ? Tmp.PathTo("outside-marker") : f.Config.ConfigRoot.Path("escaped");

        await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(id == "absolute" ? target : id, stream, CancellationToken.None));

        await Assert.That(File.Exists(target)).IsFalse();
    }

    /// <summary>From the frame down, as a command reaches it.</summary>
    [Test]
    public async Task The_disable_frame_stops_what_this_daemon_records() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        await f.Orch.HandleLaunchAgentForTest(f.Launch());
        await WaitHarness.PollUntilAsync(() => f.Transport.Connects == 1);
        var session = SessionIds.Canonical(f.Factory.Context!.PinnedSessionId)!;

        var reply = await AnswerAsync(stream => f.Orch.HandleLocalDisableSessionAsync(session, stream, CancellationToken.None)).WithinDeadlineAsync("the answer");

        await Assert.That(reply.Type).IsEqualTo(FrameType.DisableSessionAck);
        await Assert.That(AckOf(reply).Status).IsEqualTo(RecordingIpc.Stopped);
        await Assert.That(f.ClaimFiles).IsEmpty();
        await Assert.That(f.ListedSources).IsEmpty();
    }

    [Test]
    public async Task A_launch_under_an_active_profile_that_excludes_elsewhere_is_claimed_on_a_daemon_of_another_profile() {
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: ScopedActiveProfile, daemonProfile: "work");

        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        await Assert.That(f.ClaimFiles).IsNotEmpty();
        await WaitHarness.PollUntilAsync(() => f.Connections == 1);
    }

    /// <summary>The active profile is what the hook's gate reads, whichever profile the daemon runs on.</summary>
    [Test]
    public async Task A_launch_the_active_profile_excludes_takes_no_claim_on_a_daemon_of_another_profile() {
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: ActiveExcluding(Tmp.PathTo("checkout")), daemonProfile: "work");

        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        await Assert.That(f.ClaimFiles).IsEmpty();
        await Assert.That(f.Connections).IsEqualTo(0);
        await Assert.That(f.Factory.Context!.InputLog).IsNull();
    }

    /// <summary>A restart decides a source as a launch does.</summary>
    [Test]
    public async Task The_boot_picks_up_what_an_active_profile_puts_in_scope_on_a_daemon_of_another_profile() {
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: ScopedActiveProfile, daemonProfile: "work");
        f.LeaveBehind(f.Checkout);

        await f.Orch.ResumeOnBootAsync(CancellationToken.None).WithinDeadlineAsync("the boot's resumes");

        await Assert.That(f.Connections).IsEqualTo(1);
        await Assert.That(f.MarkedForImport).IsFalse();
    }

    [Test]
    public async Task The_boot_picks_up_what_a_path_list_puts_in_scope() {
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: ScopedProfile);
        f.LeaveBehind(f.Checkout);

        await f.Orch.ResumeOnBootAsync(CancellationToken.None).WithinDeadlineAsync("the boot's resumes");

        await Assert.That(f.Connections).IsEqualTo(1);
        await Assert.That(f.MarkedForImport).IsFalse();
    }

    /// <summary>Left to a hook that isn't coming, with no agent back: the tail has no other way home. A repository git
    /// names no remote for is one the hook's detection may still place.</summary>
    [Test]
    public async Task The_boot_marks_a_tail_it_leaves_to_the_hook_for_import() {
        string checkout = GitRepo.InitIn(Tmp.CreateDir("no-origin"));
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: Lists("excluded_repos", "acme/secrets"));
        f.LeaveBehind(checkout);

        await f.Orch.ResumeOnBootAsync(CancellationToken.None).WithinDeadlineAsync("the boot's resumes");

        await Assert.That(f.Connections).IsEqualTo(0);
        await Assert.That(f.MarkedForImport).IsTrue();
    }

    /// <summary>The import uploads what the mark points at, so the scope's refusal has to hold there too.</summary>
    [Test]
    public async Task The_boot_marks_no_excluded_tail_for_import() {
        string excluded = Tmp.CreateDir("excluded");
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: Excluding(excluded));
        f.LeaveBehind(excluded);

        await f.Orch.ResumeOnBootAsync(CancellationToken.None).WithinDeadlineAsync("the boot's resumes");

        await Assert.That(f.MarkedForImport).IsFalse();
        await Assert.That(f.ListedSources).IsEmpty();
    }

    /// <summary>An exclusion on the active profile binds the import as it binds the hook.</summary>
    [Test]
    public async Task The_boot_marks_nothing_the_active_profile_excludes_on_a_daemon_of_another_profile() {
        string excluded = Tmp.CreateDir("excluded");
        await using var f = new Fixture(Tmp, new StartingFactory(), daemonProfile: "work", profile: ActiveExcluding(excluded));
        f.LeaveBehind(excluded);

        await f.Orch.ResumeOnBootAsync(CancellationToken.None).WithinDeadlineAsync("the boot's resumes");

        await Assert.That(f.MarkedForImport).IsFalse();
    }

    /// <summary>Unknown lists are not absent lists: a mark here could upload exactly what an existing entry excludes.</summary>
    [Test]
    public async Task The_boot_marks_nothing_under_a_profile_it_cannot_read() {
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: UnreadableProfile);
        f.LeaveBehind(f.Checkout);

        await f.Orch.ResumeOnBootAsync(CancellationToken.None).WithinDeadlineAsync("the boot's resumes");

        await Assert.That(f.MarkedForImport).IsFalse();
        await Assert.That(f.Connections).IsEqualTo(0);
        await Assert.That(f.ListedSources.Count).IsEqualTo(1);
        await Assert.That(f.ClaimFiles).IsEmpty();
    }

    /// <summary>A path list settles at launch, so a session it puts in scope is taken ahead of its hooks and stamped.</summary>
    [Test]
    public async Task A_launch_under_a_path_list_that_excludes_elsewhere_is_claimed_with_an_input_log() {
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: ScopedProfile);

        await f.Orch.HandleLaunchAgentForTest(f.Launch());
        await WaitHarness.PollUntilAsync(() => f.Transport.Connects == 1);

        await Assert.That(f.ClaimFiles).IsNotEmpty();
        await Assert.That(f.Recorder.StamperFor(f.LaunchedSource) is InputLogStamper).IsTrue();
    }

    /// <summary>A claim here would upload a transcript the hook's gate keeps a watcher from ever seeing.</summary>
    [Test]
    public async Task A_launch_inside_an_excluded_path_takes_no_claim_and_no_input_log() {
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: Excluding(Tmp.PathTo("checkout")));

        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        await Assert.That(f.ClaimFiles).IsEmpty();
        await Assert.That(f.Connections).IsEqualTo(0);
        await Assert.That(f.Factory.Context!.InputLog).IsNull();
        await Assert.That(f.InputLogFiles).IsEmpty();
    }

    [Test]
    public async Task A_launch_inside_an_allowed_path_is_claimed() {
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: Lists("allowed_paths", Tmp.PathTo("checkout")));

        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        await Assert.That(f.ClaimFiles).IsNotEmpty();
        await WaitHarness.PollUntilAsync(() => f.Connections == 1);
    }

    /// <summary>The hook matches the keys the checkout's config gives as the daemon does, whatever its detection finds.</summary>
    [Test]
    public async Task A_launch_in_a_repository_the_deny_list_names_takes_no_claim() {
        using var repo = Repository(Tmp, "git@github.com:acme/widgets.git");
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: Lists("excluded_repos", "acme/widgets"));

        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        await Assert.That(f.ClaimFiles).IsEmpty();
        await Assert.That(f.Factory.Context!.InputLog).IsNull();
    }

    [Test]
    public async Task A_launch_in_a_repository_the_allowlist_names_is_claimed() {
        using var repo = Repository(Tmp, "git@github.com:acme/widgets.git");
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: Lists("allowed_repos", "acme/widgets"));

        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        await Assert.That(f.ClaimFiles).IsNotEmpty();
        await WaitHarness.PollUntilAsync(() => f.Connections == 1);
    }

    [Test]
    public async Task A_launch_in_a_repository_the_deny_list_does_not_name_is_claimed() {
        using var repo = Repository(Tmp, "git@github.com:acme/widgets.git");
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: Lists("excluded_repos", "acme/secrets"));

        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        await Assert.That(f.ClaimFiles).IsNotEmpty();
        await WaitHarness.PollUntilAsync(() => f.Connections == 1);
    }

    /// <summary>Whether the hook's gate admits it turns on what the hook's git says, so the daemon takes nothing ahead of
    /// the hook, and keeps the log its messages go to for the hand-over.</summary>
    [Test]
    public async Task A_launch_only_the_hooks_detection_can_place_is_left_to_the_hook() {
        using var repo = RewrittenRepository(Tmp);
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: Lists("allowed_repos", "acme/widgets"));

        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        await Assert.That(f.ClaimFiles).IsEmpty();
        await Assert.That(f.Connections).IsEqualTo(0);
        await Assert.That(f.Factory.Context!.InputLog).IsNotNull();
    }

    [Test]
    public async Task A_session_left_to_the_hook_is_stamped_once_the_hook_hands_it_over() {
        using var repo = RewrittenRepository(Tmp);
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: Lists("allowed_repos", "acme/widgets"));
        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        var reply = await HandOverAsync(f, Handed(f, session: f.LaunchedSession, subagent: null));

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.Recording);
        await Assert.That(f.Recorder.StamperFor(f.LaunchedSource) is InputLogStamper).IsTrue();
    }

    /// <summary>The hook refused it, or recorded it with a watcher, so nothing stamps from the log.</summary>
    [Test]
    public async Task A_session_left_to_the_hook_that_never_hands_it_over_keeps_no_input_log() {
        using var repo = RewrittenRepository(Tmp);
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: Lists("allowed_repos", "acme/widgets"));
        await f.Orch.HandleLaunchAgentForTest(f.Launch());
        await Assert.That(f.InputLogFiles).IsNotEmpty();

        f.Factory.Runtime!.ExitGate.SetResult();

        await WaitHarness.PollUntilAsync(() => f.InputLogFiles.Length == 0);
    }

    /// <summary>Unknown lists are not absent lists, so the hook decides.</summary>
    [Test]
    public async Task A_launch_under_a_profile_it_cannot_read_is_left_to_the_hook() {
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: UnreadableProfile);

        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        await Assert.That(f.ClaimFiles).IsEmpty();
        await Assert.That(f.Connections).IsEqualTo(0);
        await Assert.That(f.Factory.Context!.InputLog).IsNotNull();
    }

    [Test]
    public async Task A_resume_under_a_path_list_that_excludes_elsewhere_is_claimed() {
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: ScopedProfile);

        await f.Orch.HandleLaunchAgentForTest(f.Launch(resumeSession: Resumed));

        await Assert.That(f.ClaimFiles).IsNotEmpty();
        await WaitHarness.PollUntilAsync(() => f.Connections == 1);
    }

    [Test]
    public async Task A_local_spawn_under_a_path_list_that_excludes_elsewhere_is_claimed() {
        var pty = new ClaimReadingPty();
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: ScopedProfile, pty: pty, localSession: Resumed);
        pty.Read = () => f.Claims.Read(SessionIds.Canonical(Resumed)!);

        await SpawnLocallyAsync(f);

        await Assert.That(pty.AtSpawn).IsEqualTo(RecorderClaimState.DaemonFresh);
    }

    [Test]
    public async Task A_local_spawn_inside_an_excluded_path_takes_no_claim() {
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: Excluding(Tmp.PathTo("checkout")), localSession: Resumed);

        await SpawnLocallyAsync(f);

        await Assert.That(f.ClaimFiles).IsEmpty();
        await Assert.That(f.InputLogFiles).IsEmpty();
    }

    /// <summary>The hook's gate has passed by the time it hands a source over, which is how a scoped profile records.</summary>
    [Test]
    public async Task A_hook_hands_over_an_in_scope_session_under_a_profile_that_scopes_capture() {
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: ScopedProfile);
        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        var reply = await HandOverAsync(f, Handed(f));

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.Recording);
    }

    /// <summary>A source with no working directory is one no list can place.</summary>
    [Test]
    public async Task The_boot_under_a_profile_that_scopes_capture_picks_up_no_source_without_a_directory() {
        await using var f = new Fixture(Tmp, new StartingFactory(), profile: ScopedProfile);
        var left = new RecordedSource("gone", "fedcba9876543210fedcba9876543210", null, Tmp.CreateFile("left.jsonl", ""), "claude", null, false);
        new RecordedSourceList(f.Config.Store.StateDirectory(f.Config.Name), NullLogger.Instance).TryAdd(left);

        await f.Orch.ResumeOnBootAsync(CancellationToken.None).WithinDeadlineAsync("the boot's resumes");

        await Assert.That(f.Connections).IsEqualTo(0);
        await Assert.That(new RecordedSourceList(f.Config.Store.StateDirectory(f.Config.Name), NullLogger.Instance).Load()).IsEmpty();
    }

    /// <summary>A local spawn's first hook races the attach exactly as a server launch's does.</summary>
    [Test]
    public async Task A_local_spawns_claim_exists_before_its_process() {
        var pty = new ClaimReadingPty();
        await using var f = new Fixture(Tmp, new StartingFactory(), pty: pty, localSession: Resumed);
        pty.Read = () => f.Claims.Read(SessionIds.Canonical(Resumed)!);

        await SpawnLocallyAsync(f);

        await Assert.That(pty.AtSpawn).IsEqualTo(RecorderClaimState.DaemonFresh);
    }

    [Test]
    public async Task A_private_local_spawn_takes_no_claim() {
        await using var f = new Fixture(Tmp, new StartingFactory(), localSession: Resumed);

        await SpawnLocallyAsync(f, isPrivate: true);

        await Assert.That(f.ClaimFiles).IsEmpty();
    }

    [Test]
    public async Task A_local_spawn_that_never_ran_gives_its_claim_back() {
        await using var f = new Fixture(Tmp, new StartingFactory(), pty: new ThrowingPty(), localSession: Resumed);

        await SpawnLocallyAsync(f);

        await Assert.That(f.ClaimFiles).IsEmpty();
    }

    sealed class ClaimReadingPty : IPtyProcessFactory {
        public Func<RecorderClaimState>? Read { get; set; }
        public RecorderClaimState? AtSpawn { get; private set; }

        public IPtyProcess Spawn(string command, string[] args, string cwd, Dictionary<string, string>? extraEnv = null, ushort cols = 120, ushort rows = 40, IReadOnlyCollection<string>? removeEnv = null) {
            AtSpawn = Read?.Invoke();

            return new StubPtyProcess();
        }
    }

    sealed class ThrowingPty : IPtyProcessFactory {
        public IPtyProcess Spawn(string command, string[] args, string cwd, Dictionary<string, string>? extraEnv = null, ushort cols = 120, ushort rows = 40, IReadOnlyCollection<string>? removeEnv = null) =>
            throw new InvalidOperationException("The agent would not start.");
    }

    static async Task SpawnLocallyAsync(Fixture f, bool isPrivate = false) {
        var input = new MemoryStream();
        await FrameCodec.WriteAsync(input, LocalFrame.Detach(), CancellationToken.None);
        input.Position = 0;
        await using var client = new DuplexTestStream(input, new MemoryStream());

        await f.Orch.HandleLocalSpawnAsync(FrameCodec.Spawn("claude", WorkLocation.BorrowedCwd, isPrivate, f.Checkout, [], 80, 24), client, CancellationToken.None);
    }

    /// <summary>A hosted agent's first hook can run before anything after its start has, and with no claim to read it
    /// starts a watcher beside the recorder. The key is spelled as hooks spell it, dashless, or it reads as nobody's.</summary>
    [Test]
    public async Task The_claim_exists_before_the_agent_process_starts() {
        RecorderClaimState? atStart = null;
        Fixture? f = null;
        var factory = new StartingFactory(ctx => atStart = f!.Claims.Read(SessionIds.Canonical(ctx.PinnedSessionId)!));

        await using (f = new Fixture(Tmp, factory)) {
            await f.Orch.HandleLaunchAgentForTest(f.Launch());

            await Assert.That(factory.Context!.PinnedSessionId).IsNotNull();
            await Assert.That(atStart).IsEqualTo(RecorderClaimState.DaemonFresh);
        }
    }

    [Test]
    public async Task A_launched_session_is_recorded_from_where_Claude_writes_it() {
        await using var f = new Fixture(Tmp, new StartingFactory());

        await f.Orch.HandleLaunchAgentForTest(f.Launch());
        await WaitHarness.PollUntilAsync(() => f.Transport.Connects == 1);

        var pinned = f.Factory.Context!.PinnedSessionId!;
        var source = new RecordedSourceList(f.Config.Store.StateDirectory(f.Config.Name), NullLogger.Instance).Load().Single();

        await Assert.That(source.AgentId).IsEqualTo(AgentId);
        await Assert.That(source.SessionId).IsEqualTo(SessionIds.Canonical(pinned));
        await Assert.That(Path.GetFileName(source.TranscriptPath)).IsEqualTo($"{pinned}.jsonl");
        await Assert.That(source.Cwd).IsEqualTo(f.Factory.Context!.Worktree.Path);
        await Assert.That(source.SkipTitle).IsFalse();
    }

    /// <summary>A session the agent resumes names its id at launch, and already has its title.</summary>
    [Test]
    public async Task A_resumed_session_is_claimed_under_its_own_id() {
        await using var f = new Fixture(Tmp, new StartingFactory());

        await f.Orch.HandleLaunchAgentForTest(f.Launch(resumeSession: Resumed));
        await WaitHarness.PollUntilAsync(() => f.Transport.Connects == 1);

        var source = new RecordedSourceList(f.Config.Store.StateDirectory(f.Config.Name), NullLogger.Instance).Load().Single();

        await Assert.That(source.SessionId).IsEqualTo(SessionIds.Canonical(Resumed));
        await Assert.That(source.SkipTitle).IsTrue();
    }

    /// <summary>Nothing would beat the claim, and a stale hosted claim leaves the session to a catch-up that never comes.</summary>
    [Test]
    public async Task A_launch_that_never_ran_gives_its_claim_back() {
        await using var f = new Fixture(Tmp, new StartingFactory { Fails = true });

        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        await Assert.That(f.ClaimFiles).IsEmpty();
        await Assert.That(f.Connections).IsEqualTo(0);
    }

    /// <summary>A transcript line landing behind the session's end reactivates it, so the daemon's end follows the
    /// final drain.</summary>
    [Test]
    public async Task An_agents_end_follows_its_final_drain() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        var endsAtDrain = -1;

        await f.Orch.HandleLaunchAgentForTest(f.Launch());
        await WaitHarness.PollUntilAsync(() => f.Transport.Connects == 1);
        f.Transport.OnDrainComplete = _ => {
            endsAtDrain = f.Server.EndSessionReasons.Count;

            return Task.CompletedTask;
        };

        f.Factory.Runtime!.ExitGate.SetResult();
        await WaitHarness.PollUntilAsync(() => f.Server.EndSessionReasons.Count == 1);

        await Assert.That(endsAtDrain).IsEqualTo(0);
        await Assert.That(f.ClaimFiles).IsEmpty();
    }

    [Test]
    public async Task With_the_flag_off_nothing_changes() {
        await using var f = new Fixture(Tmp, new StartingFactory(), on: false);

        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        await Assert.That(f.Factory.Runtime).IsNotNull();
        await Assert.That(f.ClaimFiles).IsEmpty();
        await Assert.That(f.Connections).IsEqualTo(0);
        await Assert.That(f.Orch.RecordingIsOn).IsFalse();
        await Assert.That(LocalControlCapabilities.Advertised(f.Orch.RecordingIsOn)).IsEqualTo(LocalControlCapabilities.Current);
    }

    [Test]
    public async Task No_claim_on_a_server_without_recording() {
        await using var f = new Fixture(Tmp, new StartingFactory(), serverRecords: false);

        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        await Assert.That(f.ClaimFiles).IsEmpty();
        await Assert.That(f.Connections).IsEqualTo(0);
    }

    /// <summary>The server's answer can be a while, and no launch waits for it: this one goes on as it always has, and its
    /// hook hands the session over once the answer is in.</summary>
    [Test]
    public async Task A_launch_ahead_of_the_servers_answer_takes_no_claim_and_does_not_wait() {
        await using var f = new Fixture(Tmp, new StartingFactory(), serverRecords: null);

        await f.Orch.HandleLaunchAgentForTest(f.Launch()).WithinDeadlineAsync("the launch");

        await Assert.That(f.ClaimFiles).IsEmpty();
    }

    [Test]
    public async Task A_recording_daemon_advertises_it() {
        await using var f = new Fixture(Tmp, new StartingFactory());

        await Assert.That(LocalControlCapabilities.Advertised(f.Orch.RecordingIsOn)).Contains(RecordingIpc.Capability);
    }

    /// <summary>The capability says the frame gets an answer, and only the frame can say what this daemon holds.</summary>
    [Test]
    [Arguments(null)]
    [Arguments(false)]
    public async Task A_daemon_with_the_flag_on_advertises_it_whatever_its_server_said(bool? serverRecords) {
        await using var f = new Fixture(Tmp, new StartingFactory(), serverRecords: serverRecords);

        await Assert.That(LocalControlCapabilities.Advertised(f.Orch.RecordingIsOn)).Contains(RecordingIpc.Capability);
    }

    /// <summary>The main connection dropped, so the answer went with it while every source goes on. Nothing has been
    /// decided, and the next hook after the probe answers hands over.</summary>
    [Test]
    public async Task A_hook_between_answers_is_told_not_yet() {
        await using var f = new Fixture(Tmp, new StartingFactory(), serverRecords: null);
        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        var reply = await HandOverAsync(f, Handed(f));

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.NotYet);
        await Assert.That(f.ClaimFiles).IsEmpty();
    }

    /// <summary>A resume's first hook can beat its publish, and a refusal here would take a claim its restore is owed.</summary>
    [Test]
    public async Task A_hook_of_an_agent_not_here_yet_is_told_not_yet_between_answers() {
        await using var f = new Fixture(Tmp, new StartingFactory(), serverRecords: null);

        var reply = await HandOverAsync(f, Handed(f, agentId: "nobody"));

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.NotYet);
    }

    [Test]
    public async Task A_hook_on_a_server_without_recording_is_refused() {
        await using var f = new Fixture(Tmp, new StartingFactory(), serverRecords: false);
        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        var reply = await HandOverAsync(f, Handed(f));

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.Refused);
    }

    /// <summary>A daemon holding the source is the one thing a hook needs to know, and the server's answer has no say in it.</summary>
    [Test]
    public async Task A_source_held_here_is_taken_between_answers() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        await f.Orch.HandleLaunchAgentForTest(f.Launch());
        await WaitHarness.PollUntilAsync(() => f.Transport.Connects == 1);
        var session = SessionIds.Canonical(f.Factory.Context!.PinnedSessionId)!;

        f.Probe.Forget();
        var reply = await HandOverAsync(f, Handed(f, session: session, subagent: null));

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.Recording);
    }

    static async Task<LocalFrame> AnswerAsync(Func<Stream, Task> handle) {
        using var stream = new MemoryStream();
        await handle(stream);
        stream.Position = 0;

        return (await FrameCodec.ReadAsync(stream, CancellationToken.None))!;
    }

    const string Moved = "fedcba9876543210fedcba9876543210";

    /// <summary>A session an agent runs from the start, as discovery finds it.</summary>
    const string Own = "aaaaaaaabbbbccccddddeeeeeeeeeeee";

    /// <summary>What a hook sends for a subagent of a session in its agent's project, unless it says otherwise.</summary>
    static string Handed(Fixture f, string agentId = AgentId, string session = Moved, string? subagent = "sub-1", string? transcript = null, string? cwd = null) =>
        JsonSerializer.Serialize(
            new RecordSourceDto(agentId, session, subagent, transcript ?? f.TranscriptOf(session, subagent), "claude", cwd, false), RecordingIpcJsonContext.Default.RecordSourceDto);

    static Task<LocalFrame> HandOverAsync(Fixture f, string handed) => AnswerAsync(stream => f.Orch.HandleLocalRecordSourceAsync(handed, stream, CancellationToken.None));

    /// <summary>A subagent's hook, or a session the agent moved to: the source starts on the daemon the hook named.</summary>
    [Test]
    public async Task A_hook_hands_its_agent_a_source() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        var reply = await HandOverAsync(f, Handed(f));

        await Assert.That(reply.Type).IsEqualTo(FrameType.RecordSourceAck);
        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.Recording);
        await Assert.That(f.Claims.Read("fedcba9876543210fedcba9876543210-sub-1")).IsEqualTo(RecorderClaimState.DaemonFresh);
    }

    public enum Forged { OutsideTheProjects, ThroughASymlink, Relative, NotATranscript, AnotherSessionsFile, AnotherSubagentsFile, UnderAnotherSession, AnotherProject }

    /// <summary>The daemon outlives its agent and reads anything its user can, and what it reads goes to the server under
    /// the session the hook names. Each of these is a file a hook could point it at. A refusal leaves the hook to start a
    /// watcher, which runs as the user's own process and carries none of this.</summary>
    [Test]
    [Arguments(Forged.OutsideTheProjects)]
    [Arguments(Forged.ThroughASymlink)]
    [Arguments(Forged.Relative)]
    [Arguments(Forged.NotATranscript)]
    [Arguments(Forged.AnotherSessionsFile)]
    [Arguments(Forged.AnotherSubagentsFile)]
    [Arguments(Forged.UnderAnotherSession)]
    [Arguments(Forged.AnotherProject)]
    public async Task A_transcript_that_is_not_the_agents_is_refused(Forged forged) {
        Skip.When(forged == Forged.ThroughASymlink && OperatingSystem.IsWindows(), "creating a symlink needs privileges Windows CI lacks");

        await using var f = new Fixture(Tmp, new StartingFactory());
        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        var outside = Tmp.CreateDir("outside");
        var handed  = forged switch {
            Forged.OutsideTheProjects   => Handed(f, subagent: null, transcript: Tmp.CreateFile($"outside/{Moved}.jsonl", "secret")),
            Forged.ThroughASymlink      => Handed(f, subagent: null, transcript: Path.Combine(f.Link("escape", outside), $"{Moved}.jsonl")),
            Forged.Relative             => Handed(f, subagent: null, transcript: $"{Moved}.jsonl"),
            Forged.NotATranscript       => Handed(f, subagent: null, transcript: Path.ChangeExtension(f.TranscriptOf(Moved, null), ".txt")),
            Forged.AnotherSessionsFile  => Handed(f, subagent: null, transcript: f.TranscriptOf(Resumed, null)),
            Forged.AnotherSubagentsFile => Handed(f, transcript: f.TranscriptOf(Moved, "sub-2")),
            Forged.UnderAnotherSession  => Handed(f, transcript: f.TranscriptOf(Resumed, "sub-1")),
            _                           => Handed(f, subagent: null, transcript: Path.Combine(f.Projects, "-another-project", $"{Moved}.jsonl")),
        };

        var reply = await HandOverAsync(f, handed);

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.NotTheAgents);
        await Assert.That(f.ClaimFiles.Any(claim => claim.Contains(Moved))).IsFalse();
    }

    /// <summary>The recorder reads the file the check saw, not a name a link could be swapped under later.</summary>
    [Test]
    public async Task A_handed_transcript_is_recorded_from_where_it_resolves() {
        Skip.When(OperatingSystem.IsWindows(), "creating a symlink needs privileges Windows CI lacks");

        await using var f = new Fixture(Tmp, new StartingFactory());
        await f.Orch.HandleLaunchAgentForTest(f.Launch());
        var resolved = f.TranscriptOf(Moved, null);
        var project  = Directory.CreateDirectory(Path.GetDirectoryName(resolved)!).FullName;

        var reply = await HandOverAsync(f, Handed(f, subagent: null, transcript: Path.Combine(f.Link("linked", project), $"{Moved}.jsonl")));

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.Recording);
        await Assert.That(f.ListedSources.Single(source => source.SessionId == Moved).TranscriptPath).IsEqualTo(CanonicalPath.Resolve(resolved));
    }

    /// <summary>A project directory Claude spelled its own way still holds the agent's own session.</summary>
    [Test]
    public async Task The_agents_own_session_is_taken_from_anywhere_under_the_projects() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        await f.Orch.HandleLaunchAgentForTest(f.Launch());
        var session = SessionIds.Canonical(f.Factory.Context!.PinnedSessionId)!;

        var reply = await HandOverAsync(f, Handed(f, session: session, subagent: "sub-1", transcript: Path.Combine(f.Projects, "-spelled-its-own-way", session, "subagents", "agent-sub-1.jsonl")));

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.Recording);
    }

    [Test]
    public async Task A_session_of_another_agent_is_refused() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        await f.Orch.HandleLaunchAgentForTest(f.Launch());
        var taken = SessionIds.Canonical(f.Factory.Context!.PinnedSessionId)!;
        await f.Orch.HandleLaunchAgentForTest(f.Launch() with { AgentId = "agent-2" });

        var reply = await HandOverAsync(f, Handed(f, agentId: "agent-2", session: taken));

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.NotTheAgents);
    }

    [Test]
    public async Task A_working_directory_outside_the_agents_checkout_is_refused() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        var reply = await HandOverAsync(f, Handed(f, cwd: Tmp.CreateDir("somewhere-else")));

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.NotTheAgents);
    }

    [Test]
    public async Task A_working_directory_inside_the_agents_checkout_is_taken() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        var reply = await HandOverAsync(f, Handed(f, cwd: Path.Combine(f.Factory.Context!.Worktree.Path, "src")));

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.Recording);
    }

    /// <summary>A late hook of an agent on its way out would start a source no exit will ever finish.</summary>
    [Test]
    public async Task A_hook_of_an_agent_in_cleanup_is_refused() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        await f.Orch.HandleLaunchAgentForTest(f.Launch());
        f.Orch.GetAgentForTest(AgentId)!.CleanupStarted = 1;

        var reply = await HandOverAsync(f, Handed(f));

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.Refused);
    }

    [Test]
    public async Task A_hook_of_no_agent_here_is_refused() {
        await using var f = new Fixture(Tmp, new StartingFactory());

        var reply = await HandOverAsync(f, Handed(f, agentId: "nobody"));

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.Refused);
        await Assert.That(f.ClaimFiles).IsEmpty();
    }

    [Test]
    public async Task A_hook_on_a_daemon_with_the_flag_off_is_refused() {
        await using var f = new Fixture(Tmp, new StartingFactory(), on: false);
        await f.Orch.HandleLaunchAgentForTest(f.Launch());

        var reply = await HandOverAsync(f, Handed(f));

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.Refused);
        await Assert.That(f.ClaimFiles).IsEmpty();
    }

    [Test]
    public async Task A_malformed_hand_off_is_refused() {
        await using var f = new Fixture(Tmp, new StartingFactory());

        var reply = await AnswerAsync(stream => f.Orch.HandleLocalRecordSourceAsync("not json", stream, CancellationToken.None));

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.Refused);
    }

    /// <summary>A session-end hook's ask: the final drain has run by the time the hook hears back, so its post can't
    /// overtake the tail.</summary>
    [Test]
    public async Task A_hooks_finish_comes_back_once_the_source_has_drained() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        await f.Orch.HandleLaunchAgentForTest(f.Launch());
        await WaitHarness.PollUntilAsync(() => f.Transport.Connects == 1);
        var key = SessionIds.Canonical(f.Factory.Context!.PinnedSessionId)!;

        var reply = await AnswerAsync(stream => f.Orch.HandleLocalFinishSourceAsync(key, stream, CancellationToken.None));

        await Assert.That(reply.Type).IsEqualTo(FrameType.FinishSourceAck);
        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.Finished);
        await Assert.That(f.Transport.DrainCompletes).IsEqualTo(1);
        await Assert.That(f.Claims.Read(key)).IsEqualTo(RecorderClaimState.None);
    }

    [Test]
    public async Task A_finish_for_a_source_not_held_says_so() {
        await using var f = new Fixture(Tmp, new StartingFactory());

        var reply = await AnswerAsync(stream => f.Orch.HandleLocalFinishSourceAsync("fedcba9876543210fedcba9876543210", stream, CancellationToken.None));

        await Assert.That(reply.Text).IsEqualTo(RecordingIpc.NotHeld);
    }

    /// <summary>The agents stop first, so the last lines are in the file, and a hard stop of the daemon keeps what a
    /// resume will need.</summary>
    [Test]
    public async Task A_shutdown_stops_the_recorder() {
        var f = new Fixture(Tmp, new StartingFactory());
        await f.Orch.HandleLaunchAgentForTest(f.Launch());
        await WaitHarness.PollUntilAsync(() => f.Transport.Connects == 1);

        await f.DisposeAsync().AsTask().WithinDeadlineAsync("the shutdown");

        await Assert.That(f.Transport.DrainCompletes).IsEqualTo(1);
    }

    /// <summary>A restart's resumes run over what the last daemon left, and a source no agent came back for ends.</summary>
    [Test]
    public async Task The_boot_picks_up_what_the_last_daemon_left() {
        await using var f = new Fixture(Tmp, new StartingFactory());
        var leftBehind = new RecordedSource("gone", "fedcba9876543210fedcba9876543210", null, Tmp.CreateFile("left.jsonl", ""), "claude", null, false);
        new RecordedSourceList(f.Config.Store.StateDirectory(f.Config.Name), NullLogger.Instance).TryAdd(leftBehind);

        await f.Orch.ResumeOnBootAsync(CancellationToken.None).WithinDeadlineAsync("the boot's resumes");

        await WaitHarness.PollUntilAsync(() => f.ClaimFiles.Length == 0 && f.Transport.Detached.Contains(leftBehind.Key));
    }
}
