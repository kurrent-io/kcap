using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Cursor;
using Capacitor.Cli.Core.Harness.Kiro;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>
/// Resume is offered only where it can work: a vendor that reloads a session by its id, a directory that exists and
/// the daemon may work in, and the store the session was recorded under, resolved the way restart recovery resolves
/// it. An unknown store, a removed account or a store that moved since is never resumed into.
/// </summary>
public class AgentOrchestratorResumeInPlaceProbeTests {
    const string Session = "0123456789abcdef0123456789abcdef";

    [TempDir] public required TempDir Tmp { get; init; }

    readonly SpyHostedAgentLauncher _claude = new("claude", cliPath: "spy-claude") { SupportsResume = true };

    string ClaudeDefault => field ??= AccountDirectory.Normalize(Tmp.CreateDir(".claude"));
    string Repo          => field ??= ResolvedDir("repo");

    string ResolvedDir(string name) {
        Tmp.CreateDir(name);

        return Tmp.GetResolvedPath(name);
    }

    AccountStore Store => field ??= new AccountStore(Tmp.PathTo("accounts"));

    string Register(string id, string directory) {
        var normalized = AccountDirectory.Normalize(directory);
        Store.Mutate(r => (r with { Accounts = [.. r.Accounts, new VendorAccount(id, HarnessId.Claude, normalized, id, DateTimeOffset.UnixEpoch)] }, 0));

        return normalized;
    }

    sealed class LoadableAcp(string vendor) : IHostedAgentRuntimeFactory {
        public string CliPath            => "";
        public string Vendor             { get; } = vendor;
        public bool   SupportsUnattended => true;
        public bool   Available          { get; init; } = true;

        public bool IsAvailable() => Available;

        public bool SupportsRestartResume(string? runtimeTransport) => true;

        public Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) =>
            throw new NotSupportedException("not exercised by this test");
    }

    AgentOrchestrator Build(string? allowedRepo = null, bool cursorAvailable = true) =>
        AgentOrchestratorHarness.BuildOrchestrator(
            new CaptureServerConnection(), new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher> { [_claude.Vendor] = _claude },
            allowedRepoPath: allowedRepo ?? Repo,
            extraRuntimeFactories: [new LoadableAcp("cursor") { Available = cursorAvailable }, new LoadableAcp("kiro")],
            configure: c => {
                c.Accounts           = Store;
                c.DefaultDirectories = new Dictionary<HarnessId, string> { [HarnessId.Claude] = ClaudeDefault };
            });

    [Test]
    public async Task A_claude_session_in_its_default_store_is_resumable() {
        await using var orch = Build();

        await Assert.That(await orch.InPlaceResumeRefusalAsync("claude", Session, Repo, null, ClaudeDefault)).IsNull();
    }

    [Test]
    public async Task A_claude_session_under_a_registered_account_is_resumable() {
        var work = Register("acct-work", Tmp.CreateDir("claude-work"));
        await using var orch = Build();

        await Assert.That(await orch.InPlaceResumeRefusalAsync("claude", Session, Repo, "acct-work", work)).IsNull();
    }

    [Test]
    public async Task A_removed_account_is_refused() {
        var work = AccountDirectory.Normalize(Tmp.CreateDir("claude-work"));
        await using var orch = Build();

        await Assert.That(await orch.InPlaceResumeRefusalAsync("claude", Session, Repo, "acct-gone", work))
            .IsEqualTo(ResumeInPlaceRefusals.StoreChanged);
    }

    [Test]
    public async Task An_unregistered_store_that_is_no_longer_the_default_is_refused() {
        var old = AccountDirectory.Normalize(Tmp.CreateDir("claude-old"));
        await using var orch = Build();

        await Assert.That(await orch.InPlaceResumeRefusalAsync("claude", Session, Repo, null, old))
            .IsEqualTo(ResumeInPlaceRefusals.StoreChanged);
    }

    [Test]
    public async Task A_store_whose_link_was_retargeted_is_refused() {
        Skip.When(OperatingSystem.IsWindows(), "symlinks need a privilege on Windows");
        var target = Tmp.CreateDir("claude-target");
        var link   = Tmp.PathTo("claude-link");
        Directory.CreateSymbolicLink(link, target);
        Register("acct-link", link);
        await using var orch = Build();

        await Assert.That(await orch.InPlaceResumeRefusalAsync("claude", Session, Repo, "acct-link", link))
            .IsEqualTo(ResumeInPlaceRefusals.StoreChanged);
    }

    /// <summary>A stop marks its agent Completed as it starts, while the process can run on for the whole stop: the
    /// session stays hosted here until the stop settles.</summary>
    [Test]
    public async Task A_session_whose_agent_is_being_stopped_is_active_until_the_process_is_gone() {
        await using var orch = Build();
        var pty = new SlowToDiePtyProcess();
        orch.SeedAgentForTest("stopping-1", pty: pty, vendor: "claude").SessionId = Session;
        await using var client = new DuplexTestStream(new MemoryStream(), new MemoryStream());

        var stop = orch.HandleLocalStopAsync("stopping-1", client, default);
        await pty.Killing.WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(await orch.InPlaceResumeRefusalAsync("claude", Session, Repo, null, ClaudeDefault))
            .IsEqualTo(ResumeInPlaceRefusals.SourceActive);

        pty.Die();
        await stop.WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(await orch.InPlaceResumeRefusalAsync("claude", Session, Repo, null, ClaudeDefault)).IsNull();
    }

    /// <summary>A stop retried after one that left the process running settles on its own: the session stays hosted
    /// here until the retry does.</summary>
    [Test]
    public async Task A_session_whose_agent_is_stopped_again_is_active_until_the_retry_settles() {
        await using var orch = Build();
        var pty = new SlowToDiePtyProcess();
        orch.SeedAgentForTest("stopping-1", pty: pty, vendor: "claude").SessionId = Session;
        await using var client = new DuplexTestStream(new MemoryStream(), new MemoryStream());

        var failed = orch.HandleLocalStopAsync("stopping-1", client, default);
        await pty.Killing.WaitAsync(TimeSpan.FromSeconds(30));
        pty.Outlast();
        await failed.WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(orch.GetAgentForTest("stopping-1")!.Status).IsEqualTo("Failed");

        var retry = orch.HandleLocalStopAsync("stopping-1", client, default);
        await pty.Killing.WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(await orch.InPlaceResumeRefusalAsync("claude", Session, Repo, null, ClaudeDefault))
            .IsEqualTo(ResumeInPlaceRefusals.SourceActive);

        pty.Die();
        await retry.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    public async Task An_unknown_store_is_refused(string? configDir) {
        await using var orch = Build();

        await Assert.That(await orch.InPlaceResumeRefusalAsync("claude", Session, Repo, null, configDir))
            .IsEqualTo(ResumeInPlaceRefusals.StoreChanged);
    }

    [Test]
    public async Task A_missing_directory_is_refused() {
        await using var orch = Build();

        await Assert.That(await orch.InPlaceResumeRefusalAsync("claude", Session, Path.Combine(Repo, "gone"), null, ClaudeDefault))
            .IsEqualTo(ResumeInPlaceRefusals.DirectoryMissing);
    }

    [Test]
    public async Task A_directory_outside_the_allowed_repositories_is_refused() {
        var elsewhere = ResolvedDir("elsewhere");
        await using var orch = Build();

        await Assert.That(await orch.InPlaceResumeRefusalAsync("claude", Session, elsewhere, null, ClaudeDefault))
            .IsEqualTo(ResumeInPlaceRefusals.DirectoryNotAllowed);
    }

    [Test]
    [Arguments("claude", "not-a-guid")]
    [Arguments("cursor", "senc1abcdefghijklmnopqrstuvwxyz2")]
    [Arguments("gemini", "sess-1")]
    [Arguments("codex", Session)]
    public async Task A_session_without_a_native_resume_here_is_refused(string vendor, string session) {
        await using var orch = Build();

        await Assert.That(await orch.InPlaceResumeRefusalAsync(vendor, session, Repo, null, ClaudeDefault))
            .IsEqualTo(ResumeInPlaceRefusals.UnsupportedVendor);
    }

    [Test]
    public async Task An_acp_session_recorded_with_no_account_is_resumable_in_its_root() {
        await using var orch = Build();
        var root = Directory.CreateDirectory(orch.HarnessesForTest.Of<CursorHarness>().Paths.CursorDir).FullName;

        await Assert.That(await orch.InPlaceResumeRefusalAsync("cursor", "sess-1", Repo, null, AccountDirectory.Normalize(root))).IsNull();
        await Assert.That(await orch.InPlaceResumeRefusalAsync("cursor", "sess-1", Repo, null, ClaudeDefault))
            .IsEqualTo(ResumeInPlaceRefusals.StoreChanged);
    }

    /// <summary>The server lists a hosted KAS session by a token of its id, while its agent here holds the id itself.</summary>
    [Test]
    public async Task A_kiro_session_listed_by_its_token_is_resumable_unless_an_agent_here_runs_it() {
        const string kas = "sess_01234567-89ab-cdef-0123-456789abcdef";
        var token = SessionIds.ServerToken(kas);
        await using var orch = Build();
        var paths = orch.HarnessesForTest.Of<KiroHarness>().Paths;
        Directory.CreateDirectory(Path.Combine(paths.SessionsRoot, "3cf6183eec465fec", kas));
        var store = AccountDirectory.Normalize(paths.ConfigRoot);

        await Assert.That(await orch.InPlaceResumeRefusalAsync("kiro", token, Repo, null, store)).IsNull();

        orch.SeedAgentForTest("running-1", vendor: "kiro").SessionId = kas;

        await Assert.That(await orch.InPlaceResumeRefusalAsync("kiro", token, Repo, null, store))
            .IsEqualTo(ResumeInPlaceRefusals.SourceActive);
    }

    /// <summary>A vendor whose executable has gone cannot start the resume, so the probe does not offer it.</summary>
    [Test]
    public async Task A_vendor_that_is_not_installed_is_refused() {
        await using var orch = Build(cursorAvailable: false);
        var root = Directory.CreateDirectory(orch.HarnessesForTest.Of<CursorHarness>().Paths.CursorDir).FullName;

        await Assert.That(await orch.InPlaceResumeRefusalAsync("cursor", "sess-1", Repo, null, AccountDirectory.Normalize(root)))
            .IsEqualTo(ResumeInPlaceRefusals.UnsupportedVendor);
    }
}
