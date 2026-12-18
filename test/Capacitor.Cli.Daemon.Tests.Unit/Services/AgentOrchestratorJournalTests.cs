using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Harness.Codex;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Capacitor.Cli.Recording;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

public class AgentOrchestratorJournalTests {
    [Test]
    public async Task Launch_hands_the_factory_an_unopened_journal_and_publishes_the_opened_path_before_registration() {
        using var repoPath = GitRepo.CreateWithCommit();
        var server = new CaptureServerConnection();
        var factory = new OpeningAcpFactory();
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-journal", repoPath));

        var ctx = factory.LastContext!;
        await Assert.That(ctx.Journal).IsNotNull();
        await Assert.That(ctx.Journal!.Path).IsEqualTo(Path.Combine(orch.PidRecordRootForTest, "transcripts", AgentFileNames.For("agent-journal") + ".jsonl"));
        var row = orch.SnapshotAgentsForStatus().Single();
        await Assert.That(row.TranscriptPath).IsEqualTo(ctx.Journal.Path);
        await Assert.That(orch.ResumeLedger!.TryRead("agent-journal")!.TranscriptPath).IsEqualTo(ctx.Journal.Path);
        await Assert.That(row.TranscriptFormat).IsEqualTo(TranscriptFormats.Envelopes);
        await Assert.That(row.SessionId).IsEqualTo("acp-sess-1");
        await Assert.That(File.Exists(ctx.Journal.Path)).IsTrue();
        // The first status the server saw for this agent already carried the canonical id.
        await Assert.That(server.StatusChangedWithSession.First(c => c.AgentId == "agent-journal").SessionId).IsEqualTo("acp-sess-1");
        // Discovery never started for an envelope-sourced agent.
        await Assert.That(orch.DiscoveryStartsForTest).IsEqualTo(0);
    }

    [Test]
    public async Task Envelope_sourced_codex_keeps_the_journal_path_and_arms_no_probe() {
        using var repoPath = GitRepo.CreateWithCommit();
        var server = new CaptureServerConnection();
        var factory = new OpeningAcpFactory("codex");
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-codex-env", repoPath) with { Vendor = "codex" });
        await orch.HandleSendInputForTest(new SendInputCommand("agent-codex-env", "hello", null));

        await Assert.That(orch.SnapshotAgentsForStatus().Single().TranscriptPath).IsEqualTo(factory.LastContext!.Journal!.Path);
        await Assert.That(orch.DiscoveryStartsForTest).IsEqualTo(0);
        await Assert.That(orch.CodexProbesArmedForTest).IsEqualTo(0);
    }

    [Test]
    public async Task Cleanup_completes_the_journal_after_disposing_the_runtime() {
        using var repoPath = GitRepo.CreateWithCommit();
        var server = new CaptureServerConnection();
        var factory = new OpeningAcpFactory();
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);
        orch.GracefulExitWait = TimeSpan.FromMilliseconds(50);
        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-cleanup", repoPath));
        var journal = factory.LastContext!.Journal!;
        journal.Record(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "bye"));

        await orch.HandleLocalStopV2Async(force: true, "agent-cleanup", Stream.Null, CancellationToken.None);
        await WaitUntil(() => journal.Drained);

        await Assert.That(File.Exists(journal.Path)).IsTrue(); // agent exit never deletes a journal
        await Assert.That(JournalFiles.ReadText(journal.Path)).Contains("\"bye\"");
    }

    /// <summary>A runtime writes only to its own channel, so what lands here came through the redaction stage.</summary>
    [Test]
    public async Task A_runtime_envelope_reaches_the_journal_redacted() {
        const string token = "ghp_0123456789abcdefghij";
        using var repoPath = GitRepo.CreateWithCommit();
        var server = new CaptureServerConnection();
        var factory = new OpeningAcpFactory();
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);
        orch.GracefulExitWait = TimeSpan.FromMilliseconds(50);
        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-redacted", repoPath));
        var journal = factory.LastContext!.Journal!;
        factory.LastRuntime!.EnvelopesWriter.TryWrite(new AcpEventEnvelope(Kind: AcpEventKind.ToolResult, ToolResult: $"cat .env: {token}"));

        await orch.HandleLocalStopV2Async(force: true, "agent-redacted", Stream.Null, CancellationToken.None);
        await WaitUntil(() => journal.Drained);

        var text = JournalFiles.ReadText(journal.Path);
        await Assert.That(text).Contains("cat .env");
        await Assert.That(text).DoesNotContain(token);
    }

    /// <summary>No forwarder ever reads a refused agent's transcript, so the stage hands nothing on: a lossless one
    /// would otherwise fill and stop recording.</summary>
    [Test]
    public async Task A_refused_agents_transcript_is_journaled_and_handed_to_no_forwarder() {
        using var repoPath = GitRepo.CreateWithCommit();
        var server  = new CaptureServerConnection { RegistrationResponse = _ => new AgentRegisteredResponse(false, "superseded") };
        var factory = new OpeningAcpFactory();
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);
        orch.GracefulExitWait = TimeSpan.FromMilliseconds(50);
        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-refused", repoPath));
        var journal = factory.LastContext!.Journal!;
        await WaitUntil(() => factory.LastRuntime!.ServerBindSettledCalls == 1);

        factory.LastRuntime!.EnvelopesWriter.TryWrite(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "kept locally"));
        await WaitUntil(() => JournalFiles.ReadText(journal.Path).Contains("kept locally", StringComparison.Ordinal));

        await Assert.That(orch.GetAgentForTest("agent-refused")!.TranscriptStage!.Envelopes.Count).IsEqualTo(0);
        await orch.HandleLocalStopV2Async(force: true, "agent-refused", Stream.Null, CancellationToken.None);
    }

    /// <summary>A refusal after the server took the agent stops its forwarder while the agent runs on, so the stage is
    /// told nothing will read it either.</summary>
    [Test]
    public async Task A_transcript_whose_reregistration_is_refused_is_journaled_and_handed_to_no_forwarder() {
        using var repoPath = GitRepo.CreateWithCommit();
        var server  = new CaptureServerConnection();
        var factory = new OpeningAcpFactory();
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);
        orch.GracefulExitWait = TimeSpan.FromMilliseconds(50);
        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-refused-later", repoPath));
        var journal = factory.LastContext!.Journal!;
        var agent   = orch.GetAgentForTest("agent-refused-later")!;
        await WaitUntil(() => agent.AcpForwarder is not null);

        server.RegistrationResponse = _ => new AgentRegisteredResponse(false, "superseded");
        await server.ReRegisterAgentsHook!();
        await WaitUntil(() => agent.AcpForwarder!.RunTask.IsCompleted);

        factory.LastRuntime!.EnvelopesWriter.TryWrite(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "kept locally"));
        await WaitUntil(() => JournalFiles.ReadText(journal.Path).Contains("kept locally", StringComparison.Ordinal));

        await Assert.That(agent.TranscriptStage!.Envelopes.Count).IsEqualTo(0);
        await orch.HandleLocalStopV2Async(force: true, "agent-refused-later", Stream.Null, CancellationToken.None);
    }

    /// <summary>The quit never passes through the runtime, yet it lands behind the envelope the runtime wrote before
    /// it, though that one is still held for redaction when the quit comes. It never redacts, so the stop withholds it.</summary>
    [Test]
    public async Task A_quit_is_journaled_behind_an_envelope_held_ahead_of_it() {
        using var repoPath = GitRepo.CreateWithCommit();
        var server  = new CaptureServerConnection();
        var factory = new OpeningAcpFactory();
        var held    = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);
        orch.GracefulExitWait = TimeSpan.FromMilliseconds(50);
        orch.TranscriptRedaction = (e, _) => {
            if (e.Text != "held") return e;
            held.TrySetResult();
            return null;
        };
        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-quit-order", repoPath));
        var journal = factory.LastContext!.Journal!;

        factory.LastRuntime!.EnvelopesWriter.TryWrite(new AcpEventEnvelope(Kind: AcpEventKind.AssistantText, Text: "held"));
        await held.Task.WaitAsync(WaitHarness.AcpHangGuard);
        await orch.DeliverInputAsync(orch.GetAgentForTest("agent-quit-order")!, "/quit", null);
        await orch.HandleLocalStopV2Async(force: true, "agent-quit-order", Stream.Null, CancellationToken.None);
        await WaitUntil(() => journal.Drained);

        var texts = JournalFiles.ReadLines(journal.Path).Skip(1)
            .Select(l => EnvelopeJournalFormat.TryRead(l, out var e) ? e.Text : null)
            .Where(t => t is SecretRedactor.RedactedMarker or "/quit").ToList();
        await Assert.That(texts).IsEquivalentTo(new string?[] { SecretRedactor.RedactedMarker, "/quit" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Factory_failure_after_open_deletes_only_a_journal_this_launch_created() {
        using var repoPath = GitRepo.CreateWithCommit();
        var server = new CaptureServerConnection();
        var factory = new FailingAfterOpenFactory();
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-fail-fresh", repoPath));
        await Assert.That(File.Exists(factory.LastJournal!.Path)).IsFalse();

        // A pre-existing file (a rebind whose factory fails) keeps the prior incarnation's bytes.
        var existing = TranscriptJournal.ForAgent(orch.PidRecordRootForTest, "agent-fail-rebind", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, TimeProvider.System);
        existing.Open("/w", null); await existing.CompleteAsync();
        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-fail-rebind", repoPath));
        await Assert.That(File.Exists(existing.Path)).IsTrue();
        await Assert.That(JournalFiles.ReadLines(existing.Path).Length).IsEqualTo(2); // its header plus the failed launch's header
    }

    /// <summary>A failed launch that reopened a session removes the copy of the session's journal it started from, whether
    /// its runtime opened the journal or failed first, and leaves the journal it copied.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_failed_resume_removes_the_journal_it_copied(bool opens) {
        using var repoPath = GitRepo.CreateWithCommit();
        var factory = new FailingAfterOpenFactory { Opens = opens };
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);
        var prior = TranscriptJournal.ForAgent(orch.PidRecordRootForTest, "agent-before", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, TimeProvider.System);
        prior.Open("/w", null); await prior.CompleteAsync();
        TranscriptJournal.NameForSession(orch.PidRecordRootForTest, "sess_resumed", prior.Path);

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-fail-resume", repoPath) with { ResumeSessionId = "sess_resumed" });

        await Assert.That((File.Exists(factory.LastJournal!.Path), File.Exists(prior.Path))).IsEqualTo((false, true));
    }

    sealed class FailingAfterOpenFactory(string vendor = "cursor") : IHostedAgentRuntimeFactory {
        public string CliPath => "x"; public string Vendor => vendor; public bool SupportsUnattended => false;
        public TranscriptJournal? LastJournal { get; private set; }
        public bool Opens { get; init; } = true;
        public bool IsAvailable() => true;
        public Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) {
            LastJournal = ctx.Journal;
            if (Opens) ctx.Journal?.Open(ctx.Worktree.Path, ctx.Model);
            throw new InvalidOperationException("boom");
        }
    }

    [Test]
    public async Task Failed_launch_completes_its_own_journal_when_the_id_collides_with_a_live_agent() {
        using var repoPath = GitRepo.CreateWithCommit();
        var server = new CaptureServerConnection();
        var liveFactory = new OpeningAcpFactory();
        var failingFactory = new FailingAfterOpenFactory("cursor-collide");
        // No allowedRepoPath: BorrowAuthorizer compares the CANONICAL cwd against it, and the
        // macOS temp root (/var, a symlink into /private) would fail that match against the raw path.
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            extraRuntimeFactories: [liveFactory, failingFactory]);

        // A live agent already holds "agent-collide" when the second, doomed launch for the SAME
        // id starts — the pre-publish failure below must not route through the live agent's
        // CleanupAgentAsync teardown.
        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-collide", repoPath));

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-collide", repoPath) with {
            Vendor = failingFactory.Vendor, Borrowed = true, BorrowCwd = repoPath
        });

        await Assert.That(failingFactory.LastJournal!.Drained).IsTrue();
        await Assert.That(orch.SnapshotAgentsForStatus().Single(a => a.Id == "agent-collide").Vendor).IsEqualTo("cursor");
    }

    [Test]
    public async Task Codex_preflight_failure_after_open_discards_the_journal() {
        using var repoPath = GitRepo.CreateWithCommit();
        var server = new CaptureServerConnection();
        var factory = new FailingWithCodexPreflightFactory();
        await using var orch = AgentOrchestratorHarness.BuildOrchestrator(server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher>(),
            allowedRepoPath: repoPath, extraRuntimeFactories: [factory]);

        await orch.HandleLaunchAgentForTest(AgentOrchestratorHarness.NewCursorLaunch("agent-codex-preflight", repoPath));

        var journal = factory.LastJournal!;
        await Assert.That(File.Exists(journal.Path)).IsFalse();
        await Assert.That(journal.Drained).IsTrue();
    }

    /// The inner Codex-preflight catch has its own return, before the outer catch's journal
    /// cleanup — this pins that arm discards the journal too. Vendor "cursor" is fine here: the
    /// catch filters on exception type, not vendor.
    sealed class FailingWithCodexPreflightFactory : IHostedAgentRuntimeFactory {
        public string CliPath => "x"; public string Vendor => "cursor"; public bool SupportsUnattended => false;
        public TranscriptJournal? LastJournal { get; private set; }
        public bool Opens { get; init; } = true;
        public bool IsAvailable() => true;
        public Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) {
            LastJournal = ctx.Journal;
            if (Opens) ctx.Journal?.Open(ctx.Worktree.Path, ctx.Model);
            throw new CodexHooksNotInstalledException("Run plugin install --codex");
        }
    }

    static async Task WaitUntil(Func<bool> condition) {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        await Assert.That(condition()).IsTrue();
    }

    /// The real factories call Open before constructing the runtime; this double does the same.
    sealed class OpeningAcpFactory(string vendor = "cursor") : IHostedAgentRuntimeFactory {
        readonly SpyAcpHostedAgentRuntimeFactory _inner = new(vendor);
        public string CliPath => _inner.CliPath;
        public string Vendor => _inner.Vendor;
        public bool SupportsUnattended => false;
        public RuntimeStartContext? LastContext => _inner.LastContext;
        public FakeAcpRuntime? LastRuntime => _inner.LastRuntime;
        public bool IsAvailable() => true;
        public Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) {
            ctx.Journal?.Open(ctx.Worktree.Path, ctx.Model);
            return _inner.StartAsync(ctx, ct);
        }
    }
}
