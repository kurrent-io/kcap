using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.SharedWorkspaces;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Services.SharedWorkspaces;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core.Enums;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>A guest launches into the tree a group's workspace holds, and no teardown, failed launch or boot sweep
/// removes a tree while the store holds it.</summary>
[ParallelLimiter<SubprocessLimit>]
public class AgentOrchestratorSharedWorkspaceTests : IAsyncDisposable {
    [TempDir] public required TempDir Tmp { get; init; }

    readonly GitRepo                      _repo    = GitRepo.CreateWithCommit("shared-workspace-launch");
    readonly CaptureServerConnection      _server  = new();
    readonly SpyHostedAgentRuntimeFactory _factory = new("cursor");
    readonly SpyHostedAgentRuntimeFactory _failing = new("kiro") { StartThrow = new InvalidOperationException("the agent died at start") };
    readonly SpyHostedAgentLauncher       _launcher = new("cursor", "spy-cursor");

    readonly SpyHostedAgentRuntimeFactory _codex   = new("codex") { LocatesByCwd = true };
    // Set by a test before Orch is first read.
    readonly StrongBox<WireMockServer?>   _attachmentsApi = new();
    readonly StrongBox<FakeTimeProvider?> _clock          = new();
    UserHome?                             _home;

    // Worktrees under a resolved root, so a host's own path and the hold's spell the tree alike, as Codex's cwd does.
    AgentOrchestrator Orch => field ??= AgentOrchestratorHarness.BuildOrchestrator(
        _server, new SpyPtyProcessFactory(), new Dictionary<string, IHostedAgentLauncher> { ["cursor"] = _launcher },
        allowedRepoPath: _repo.Path, extraRuntimeFactories: [_factory, _failing, _codex],
        configure: c => {
            _home          = c.Home;
            c.WorktreeRoot = CanonicalPath.Resolve(c.WorktreeRoot);
        },
        httpClientFactory: _attachmentsApi.Value is { } api ? new UrlHttpClientFactory(api.Url!) : null,
        timeProvider: _clock.Value);

    string CodexSessions => new CodexPaths(_home!, null).Sessions;

    SharedWorkspaceHolds Holds => Orch.SharedWorkspaceHolds;

    string HeldPath => Holds.Find("g1")!.Path;

    LaunchAgentCommand Cmd(string agentId, string vendor = "cursor") =>
        new(agentId, "work", "default", null, _repo.Path, null, null, Vendor: vendor);

    public async ValueTask DisposeAsync() {
        await Orch.DisposeAsync();
        _attachmentsApi.Value?.Dispose();
        _repo.Dispose();
    }

    async Task<AgentInstance> Launch(LaunchAgentCommand cmd) {
        await Orch.HandleLaunchAgentForTest(cmd);

        return Orch.GetAgentForTest(cmd.AgentId) ?? throw new InvalidOperationException(
            $"{cmd.AgentId} did not launch: {string.Join("; ", _server.LaunchFailedCalls.Select(c => c.Reason))}");
    }

    async Task<string> LaunchFailure(LaunchAgentCommand cmd) {
        await Orch.HandleLaunchAgentForTest(cmd);

        return _server.LaunchFailedCalls.Single(c => c.AgentId == cmd.AgentId).Reason;
    }

    async Task<AgentInstance> AdoptedHost() {
        var host = await Launch(Cmd("host"));
        var held = await Orch.SharedWorkspaces.AdoptAsync(new("g1", "host", "c1"));
        if (held.Outcome != SharedWorkspaceOutcomes.Held) throw new InvalidOperationException($"adopt answered {held.Outcome} {held.Reason}");

        return host;
    }

    Task Exit(AgentInstance agent) => Orch.CleanupAgentForTest(agent.Id);

    [Test]
    public async Task Host_exit_keeps_a_held_worktree() {
        var host = await AdoptedHost();

        await Exit(host);

        await Assert.That(Directory.Exists(host.Worktree.Path)).IsTrue();
        await Assert.That(Holds.IsHeld(host.Worktree.Path)).IsTrue();
        await Assert.That(Holds.Find("g1")!.Agents).IsEmpty();
        await Assert.That((_launcher.KeepingTreeLinkCleanups, _launcher.TreeLinkCleanups, _launcher.CleanupCalls)).IsEqualTo((1, 0, 0));
    }

    [Test]
    public async Task A_guest_launches_writable_into_the_held_path() {
        await AdoptedHost();

        var guest = await Launch(Cmd("guest") with { SharedWorkspace = new("g1", HeldPath) });

        await Assert.That(guest.Work).IsEqualTo(WorkLocation.Shared);
        await Assert.That(guest.Worktree.Path).IsEqualTo(HeldPath);
        await Assert.That(guest.Worktree.OwnsBranch).IsFalse();
        await Assert.That(_factory.LastContext!.Work).IsEqualTo(WorkLocation.Shared);
        await Assert.That(Holds.Find("g1")!.Agents).Contains(guest.Id);
    }

    /// <summary>The wire names the tree in its own spelling; the store's resolved path is the one launched into.</summary>
    [Test]
    public async Task A_wire_path_spelled_through_a_link_still_launches_into_the_held_path() {
        var host = await AdoptedHost();
        var link = Tmp.PathTo("link-to-tree");
        Directory.CreateSymbolicLink(link, host.Worktree.Path);

        var guest = await Launch(Cmd("guest") with { SharedWorkspace = new("g1", link) });

        await Assert.That(guest.Worktree.Path).IsEqualTo(HeldPath);
    }

    [Test]
    public async Task A_wire_path_that_differs_from_the_hold_is_refused() {
        await AdoptedHost();

        var reason = await LaunchFailure(Cmd("guest") with { SharedWorkspace = new("g1", "/elsewhere") });

        await Assert.That(reason).StartsWith($"{SharedWorkspaceLaunchFailureCodes.Mismatch}: ");
        await Assert.That(Holds.Find("g1")!.Agents).DoesNotContain("guest");
    }

    [Test]
    public async Task An_unknown_workspace_is_refused() {
        var reason = await LaunchFailure(Cmd("guest") with { SharedWorkspace = new("nope", Tmp.Path) });

        await Assert.That(reason).StartsWith($"{SharedWorkspaceLaunchFailureCodes.Unknown}: ");
        await Assert.That(_factory.StartCalls).IsEqualTo(0);
    }

    /// <summary>A released workspace takes no new holder, so its last holder's exit is what removes the tree.</summary>
    [Test]
    public async Task A_released_workspace_is_refused_as_unknown() {
        await AdoptedHost();
        await Orch.SharedWorkspaces.ReleaseAsync(new("g1", "c2"));

        var reason = await LaunchFailure(Cmd("guest") with { SharedWorkspace = new("g1", HeldPath) });

        await Assert.That(reason).StartsWith($"{SharedWorkspaceLaunchFailureCodes.Unknown}: ");
        await Assert.That(Holds.Find("g1")!.Agents).DoesNotContain("guest");
    }

    [Test]
    public async Task A_shared_launch_that_also_borrows_is_refused() {
        await AdoptedHost();

        var reason = await LaunchFailure(Cmd("guest") with { SharedWorkspace = new("g1", HeldPath), Borrowed = true, BorrowCwd = HeldPath });

        await Assert.That(reason).StartsWith($"{SharedWorkspaceLaunchFailureCodes.Borrowed}: ");
    }

    [Test]
    public async Task A_failed_guest_launch_never_removes_the_shared_tree() {
        var host = await AdoptedHost();

        await LaunchFailure(Cmd("guest", "kiro") with { SharedWorkspace = new("g1", HeldPath) });

        await Assert.That(Directory.Exists(host.Worktree.Path)).IsTrue();
        await Assert.That(Holds.Find("g1")!.Agents).IsEquivalentTo(["host"]);
    }

    [Test]
    public async Task The_last_holder_after_release_removes_the_tree() {
        var host  = await AdoptedHost();
        var guest = await Launch(Cmd("guest") with { SharedWorkspace = new("g1", HeldPath) });

        var release = await Orch.SharedWorkspaces.ReleaseAsync(new("g1", "c2"));
        await Exit(guest);
        var afterGuest = Directory.Exists(host.Worktree.Path);
        await Exit(host);

        await Assert.That(release.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Held);
        await Assert.That(afterGuest).IsTrue();
        await Assert.That(Directory.Exists(host.Worktree.Path)).IsFalse();
        await Assert.That(Holds.Find("g1")!.FinalOutcome).IsEqualTo(SharedWorkspaceOutcomes.Released);
        await Assert.That(_launcher.TreeLinkCleanups).IsEqualTo(1);
    }

    /// <summary>A ledger that cannot be read may name the tree for a resume, so the last holder leaving keeps it.</summary>
    [Test]
    [ExcludeOn(OS.Windows)] // the read is failed through the file's mode
    [UnsupportedOSPlatform("windows")]
    public async Task An_unreadable_ledger_keeps_a_released_tree() {
        var host = await AdoptedHost();
        await Orch.SharedWorkspaces.ReleaseAsync(new("g1", "c2"));
        var unreadable = Orch.ResumeLedger!.EntryPath("someone-else");
        File.WriteAllText(unreadable, "{}");
        File.SetUnixFileMode(unreadable, UnixFileMode.None);

        try {
            await Exit(host);
        } finally {
            File.SetUnixFileMode(unreadable, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        await Assert.That(Directory.Exists(host.Worktree.Path)).IsTrue();
        await Assert.That(Holds.Find("g1")!.FinalOutcome).IsNull();
        await Assert.That(_launcher.TreeLinkCleanups).IsEqualTo(0);
    }

    /// <summary>A host being torn down is neither live nor resumable, so an adopt racing its exit cannot hold the
    /// tree its teardown is removing.</summary>
    [Test]
    public async Task A_host_in_teardown_is_neither_live_nor_resumable() {
        var host = await Launch(Cmd("host"));

        host.CleanupStarted = 1;

        await Assert.That(Orch.LiveWorktreeOf("host")).IsNull();
        await Assert.That(Orch.LedgerWorktreeOf("host")).IsNull();
    }

    [Test]
    public async Task An_unreadable_ledger_entry_reads_as_no_host() {
        var entry = Orch.ResumeLedger!.EntryPath("absent");
        Directory.CreateDirectory(entry);

        await Assert.That(Orch.LedgerWorktreeOf("absent")).IsNull();
    }

    [Test]
    public async Task The_boot_sweep_keeps_every_held_path() {
        var config   = new DaemonConfig { WorktreeRoot = Tmp.CreateDir("worktrees"), AllowedRepoPaths = [_repo.Path] };
        var manager  = new WorktreeManager(config, NullLogger<WorktreeManager>.Instance, NoSnapshotBarrier.Instance, TimeProvider.System);
        var held     = await manager.CreateAsync(_repo.Path);
        var unheld   = await manager.CreateAsync(_repo.Path);
        var holds    = new SharedWorkspaceHolds(Tmp.CreateDir("state"), TimeProvider.System);
        holds.Adopt("g1", held.Path, "host");

        var keep = DaemonRunner.WorktreeSweepKeepSet(ledgerReadable: true, ledgerPaths: [], holds, holdsReadable: holds.Load());
        await manager.CleanupOrphanedAsync(keep);

        await Assert.That(Directory.Exists(held.Path)).IsTrue();
        await Assert.That(Directory.Exists(unheld.Path)).IsFalse();
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, false)]
    public async Task The_boot_sweep_is_skipped_when_either_keep_set_is_unreadable(bool ledgerReadable, bool holdsReadable) {
        var holds = new SharedWorkspaceHolds(Tmp.CreateDir("state"), TimeProvider.System);

        await Assert.That(DaemonRunner.WorktreeSweepKeepSet(ledgerReadable, [], holds, holdsReadable)).IsNull();
    }

    /// <summary>A rollout Codex wrote for <paramref name="cwd"/>, stamped <paramref name="age"/> ago in local time as
    /// Codex names it. Answers the session id the locator reports for it.</summary>
    string StageRollout(string cwd, TimeSpan age = default) {
        var id      = Guid.NewGuid();
        var stamped = TimeProvider.System.GetLocalNow() - age;
        var meta    = new JsonObject { ["type"] = "session_meta", ["payload"] = new JsonObject { ["id"] = id.ToString("D"), ["cwd"] = cwd } };
        new TempDirHandle(CodexSessions).CreateFile(
            [Stamp("yyyy"), Stamp("MM"), Stamp("dd"), $"rollout-{Stamp("yyyy-MM-dd")}T{Stamp("HH-mm-ss")}-{id:D}.jsonl"],
            meta.ToJsonString() + "\n");

        return id.ToString("N");

        string Stamp(string format) => stamped.ToString(format, CultureInfo.InvariantCulture);
    }

    static async Task<string?> LinkedSession(AgentInstance agent) {
        for (var deadline = DateTime.UtcNow.AddSeconds(15); agent.VendorSession is null && DateTime.UtcNow < deadline;)
            await Task.Delay(50);

        return agent.VendorSession;
    }

    [Test]
    public async Task An_app_server_codex_is_found_by_its_thread_id() {
        _codex.LocatesByCwd = false;
        _codex.AcpRuntime   = ctx => new FakeAcpRuntime { Vendor = "codex", AcpSessionId = "t1", Cwd = ctx.Worktree.Path };
        await AdoptedHost();

        var guest = await Launch(Cmd("guest", "codex") with { SharedWorkspace = new("g1", HeldPath) });

        await Assert.That(guest.VendorSession).IsEqualTo("t1");
        await Assert.That(Orch.DiscoveryStartsForTest).IsEqualTo(0);
    }

    /// <summary>The host's rollout is the one closest to the guest's spawn, so only the neighbour rule passes it over.</summary>
    [Test]
    public async Task A_pty_codex_rules_out_its_neighbours_sessions() {
        var host = await AdoptedHost();
        var other = StageRollout(HeldPath, TimeSpan.FromSeconds(3));
        host.VendorSession = StageRollout(HeldPath, TimeSpan.FromSeconds(1));

        var guest = await Launch(Cmd("guest", "codex") with { SharedWorkspace = new("g1", HeldPath) });

        await Assert.That(await LinkedSession(guest)).IsEqualTo(other);
    }

    /// <summary>Completes once <paramref name="agentId"/> starts waiting for its turn in a shared tree.</summary>
    Task Waiting(string agentId) {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Orch.TreeTurnWaitingForTest = id => { if (id == agentId) waiting.TrySetResult(); };

        return waiting.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    LaunchAgentCommand Guest(string agentId) => Cmd(agentId, "codex") with { SharedWorkspace = new("g1", HeldPath) };

    [Test]
    public async Task Pty_codex_launches_into_one_tree_wait_for_the_previous_ones_session() {
        await AdoptedHost();
        var first   = await Launch(Guest("first"));
        var waiting = Waiting("second");

        var second = Orch.HandleLaunchAgentForTest(Guest("second"));
        await waiting;
        var startsWhileUnlinked = _codex.StartCalls;
        var firstSession = StageRollout(HeldPath);
        await second.WaitAsync(TimeSpan.FromSeconds(15));

        await Assert.That(startsWhileUnlinked).IsEqualTo(1);
        await Assert.That(first.VendorSession).IsEqualTo(firstSession);
        await Assert.That(_codex.StartCalls).IsEqualTo(2);
    }

    /// <summary>The wait is off the server's one lane: a launch into another tree and a stop both run through it.</summary>
    [Test]
    public async Task A_stop_and_another_trees_launch_run_while_a_shared_launch_waits() {
        await AdoptedHost();
        await Launch(Guest("first"));
        var waiting = Waiting("second");
        var second  = Orch.HandleLaunchAgentForTest(Guest("second"));
        await waiting;

        var elsewhere = await Launch(Cmd("elsewhere")).WaitAsync(TimeSpan.FromSeconds(5));
        await Orch.HandleServerStopAgentForTest("second").WaitAsync(TimeSpan.FromSeconds(5));
        await second.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(elsewhere.Worktree.Path).IsNotEqualTo(HeldPath);
        await Assert.That(_codex.StartCalls).IsEqualTo(1);
        await Assert.That(Orch.GetAgentForTest("second")).IsNull();
        await Assert.That(_server.LaunchFailedCalls.Single(c => c.AgentId == "second").Reason).IsEqualTo(AgentOrchestrator.LaunchCancelledReason);
    }

    /// <summary>A launch that never links holds its turn for one bound from when it took it, not for its life.</summary>
    [Test]
    public async Task A_turn_that_never_links_lets_go_after_the_bound() {
        await AdoptedHost();
        Orch.SharedTreeLaunchWait = TimeSpan.FromMilliseconds(200);
        await Launch(Guest("first"));

        await Launch(Guest("second")).WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(_codex.StartCalls).IsEqualTo(2);
    }

    [Test]
    public async Task A_tree_nobody_waits_for_keeps_no_gate() {
        await AdoptedHost();
        var guest = await Launch(Guest("guest"));
        StageRollout(HeldPath);
        await LinkedSession(guest);

        for (var deadline = DateTime.UtcNow.AddSeconds(5); Orch.SharedTreeGatesForTest > 0 && DateTime.UtcNow < deadline;)
            await Task.Delay(20);

        await Assert.That(Orch.SharedTreeGatesForTest).IsEqualTo(0);
    }

    /// <summary>A host launched before its tree was shared took no turn, so a guest waits for the host's session too.</summary>
    [Test]
    public async Task A_codex_host_and_its_guest_each_link_their_own_rollout() {
        var host = await Launch(Cmd("host", "codex"));
        await Orch.SharedWorkspaces.AdoptAsync(new("g1", "host", "c1"));
        var waiting = Waiting("guest");

        var launching = Orch.HandleLaunchAgentForTest(Guest("guest"));
        await waiting;
        var hostSession = StageRollout(HeldPath);
        await launching.WaitAsync(TimeSpan.FromSeconds(15));
        var guest = Orch.GetAgentForTest("guest")!;
        var guestSession = StageRollout(HeldPath, TimeSpan.FromSeconds(-2));

        await Assert.That(host.Worktree.Path).IsEqualTo(HeldPath);
        await Assert.That(await LinkedSession(host)).IsEqualTo(hostSession);
        await Assert.That(await LinkedSession(guest)).IsEqualTo(guestSession);
    }

    /// <summary>A host whose tree became shared after its discovery began still passes over a guest's session, even
    /// one written closer to the host's spawn. The clock is held so the host looks only when the test advances it.</summary>
    [Test]
    public async Task An_unlinked_host_passes_over_a_linked_guests_session() {
        _clock.Value = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var host = await Launch(Cmd("host", "codex"));
        await Orch.SharedWorkspaces.AdoptAsync(new("g1", "host", "c1"));
        Orch.SharedTreeLaunchWait = TimeSpan.Zero;
        var guestSession = StageRollout(HeldPath);

        var guest = await Launch(Guest("guest"));
        await Assert.That(await LinkedSession(guest)).IsEqualTo(guestSession);
        var hostSession = StageRollout(HeldPath, TimeSpan.FromSeconds(-2));
        _clock.Value.Advance(TimeSpan.FromSeconds(3));

        await Assert.That(await LinkedSession(host)).IsEqualTo(hostSession);
    }

    [Test]
    public async Task Guest_attachments_land_outside_the_tree() {
        const string id = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var api = _attachmentsApi.Value = WireMockServer.Start();
        api.Given(Request.Create().WithPath($"/api/attachments/{id}").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody(new byte[] { 1, 2, 3 })
                .WithHeader("Content-Disposition", "attachment; filename=\"f.png\""));
        await AdoptedHost();

        var guest = await Launch(Cmd("guest") with { SharedWorkspace = new("g1", HeldPath), AttachmentIds = [id] });

        var attached = AttachmentPathOf(guest, _factory.LastContext!.Prompt!);
        await Assert.That(File.Exists(attached)).IsTrue();
        await Assert.That(CanonicalPath.IsWithin(attached, HeldPath)).IsFalse();
    }

    /// <summary>Set before anything is sent to the guest, so a launcher can let it read there from the start.</summary>
    [Test]
    public async Task Every_guest_gets_its_attachment_store_up_front() {
        await AdoptedHost();

        var guest = await Launch(Cmd("guest") with { SharedWorkspace = new("g1", HeldPath) });

        var store = _factory.LastContext!.AttachmentsDirectory;
        await Assert.That(store).IsEqualTo(Orch.AttachmentStore.DirectoryFor(guest.Id));
        await Assert.That(Directory.Exists(store)).IsTrue();
    }

    static string AttachmentPathOf(AgentInstance agent, string prompt) {
        const string opening = "[Attached files: ";
        var listed = prompt[(prompt.LastIndexOf(opening, StringComparison.Ordinal) + opening.Length)..].TrimEnd(']');

        return Path.IsPathRooted(listed) ? listed : Path.Combine(agent.Worktree.Path, listed);
    }

    /// <summary>An entry no read can open may be one a resume needs, so the boot sweep keeps every tree.</summary>
    [Test]
    [ExcludeOn(OS.Windows)] // the read is failed through the file's mode
    [UnsupportedOSPlatform("windows")]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_unreadable_ledger_entry_skips_the_boot_sweep(bool participant) {
        var ledger     = participant ? Orch.ParticipantLedger! : Orch.ResumeLedger!;
        var unreadable = ledger.EntryPath("someone-else");
        Directory.CreateDirectory(Path.GetDirectoryName(unreadable)!);
        File.WriteAllText(unreadable, "{}");
        File.SetUnixFileMode(unreadable, UnixFileMode.None);

        bool readable;
        try {
            readable = Orch.LoadResumeLedger();
        } finally {
            File.SetUnixFileMode(unreadable, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        await Assert.That(DaemonRunner.WorktreeSweepKeepSet(readable, Orch.LedgerWorktreePaths(), Holds, holdsReadable: true)).IsNull();
    }
}
