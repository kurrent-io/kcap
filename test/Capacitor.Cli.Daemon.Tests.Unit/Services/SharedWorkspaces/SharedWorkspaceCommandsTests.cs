using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.SharedWorkspaces;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Services.SharedWorkspaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services.SharedWorkspaces;

[ParallelLimiter<SubprocessLimit>]
public class SharedWorkspaceCommandsTests : IDisposable {
    [TempDir] public required TempDir Tmp { get; init; }

    readonly GitRepo _repo = GitRepo.CreateWithCommit("shared-workspace-source");

    readonly FakeHostAgents _agents = new();

    string HostTree => field ??= AddDetachedWorktree("host-tree");

    SharedWorkspaceHolds Holds => field ??= new SharedWorkspaceHolds(Tmp.PathTo("state"), TimeProvider.System);

    SharedWorkspaceCommands Commands => field ??= new SharedWorkspaceCommands(
        Holds, _agents,
        new WorktreeManager(new DaemonConfig(), NullLogger<WorktreeManager>.Instance, NoSnapshotBarrier.Instance, TimeProvider.System),
        NullLogger.Instance);

    public void Dispose() {
        Commands.Dispose();
        _repo.Dispose();
    }

    string AddDetachedWorktree(string name) {
        var path = Tmp.PathTo(name);
        _repo.Do("worktree", "add", "-q", "--detach", path);

        return path;
    }

    async Task<SharedWorkspaceResponse> AdoptLiveHost() {
        _agents.Live["host"] = (HostTree, WorkLocation.OwnedWorktree);

        return await Commands.AdoptAsync(new("g1", "host", "c1"));
    }

    [Test]
    public async Task Adopting_a_live_owned_host_holds_its_tree() {
        var r = await AdoptLiveHost();

        await Assert.That(r.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Held);
        await Assert.That(r.Path).IsEqualTo(Holds.Find("g1")!.Path);
        await Assert.That(Holds.FindByPath(HostTree)?.WorkspaceId).IsEqualTo("g1");
        await Assert.That(Holds.Find("g1")!.Agents).IsEquivalentTo(["host"]);
    }

    [Test]
    public async Task Adopting_the_same_workspace_twice_answers_held_again() {
        await AdoptLiveHost();
        _agents.Live.Clear();

        var again = await Commands.AdoptAsync(new("g1", "host", "c2"));

        await Assert.That(again.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Held);
        await Assert.That(again.Path).IsEqualTo(Holds.Find("g1")!.Path);
    }

    [Test]
    [Arguments(WorkLocation.BorrowedCwd)]
    [Arguments(WorkLocation.InPlace)]
    public async Task A_host_in_the_users_own_checkout_is_refused(WorkLocation work) {
        _agents.Live["host"] = (HostTree, work);

        var r = await Commands.AdoptAsync(new("g1", "host", "c1"));

        await Assert.That(r.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Refused);
        await Assert.That(r.Reason).IsEqualTo(SharedWorkspaceLaunchFailureCodes.HostNotOwned);
        await Assert.That(Holds.Find("g1")).IsNull();
    }

    [Test]
    public async Task A_resumable_in_place_host_is_refused_as_not_owned() {
        _agents.Ledger["host"] = (HostTree, WorkLocation.InPlace);

        var r = await Commands.AdoptAsync(new("g1", "host", "c1"));

        await Assert.That(r.Reason).IsEqualTo(SharedWorkspaceLaunchFailureCodes.HostNotOwned);
    }

    [Test]
    public async Task A_resumable_host_is_adopted_from_the_ledger() {
        _agents.Ledger["host"] = (HostTree, WorkLocation.OwnedWorktree);

        var r = await Commands.AdoptAsync(new("g1", "host", "c1"));

        await Assert.That(r.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Held);
        await Assert.That(Holds.IsHeld(HostTree)).IsTrue();
    }

    [Test]
    public async Task A_host_neither_live_nor_resumable_is_refused() {
        var r = await Commands.AdoptAsync(new("g1", "host", "c1"));

        await Assert.That(r.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Refused);
        await Assert.That(r.Reason).IsEqualTo(SharedWorkspaceLaunchFailureCodes.HostNotResumable);
    }

    [Test]
    public async Task A_second_workspace_over_a_held_path_is_refused() {
        await AdoptLiveHost();

        var r = await Commands.AdoptAsync(new("g2", "host", "c2"));

        await Assert.That(r.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Refused);
        await Assert.That(r.Reason).IsEqualTo(SharedWorkspaceLaunchFailureCodes.PathAlreadyShared);
        await Assert.That(Holds.Find("g2")).IsNull();
    }

    /// <summary>A closed group's release answers held while its host still runs in the tree; the host's next group
    /// takes the tree over, on disk, and the closed group's retried release then answers released.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_new_workspace_takes_over_a_released_hold_only_its_host_and_ended_agents_hold(bool withEndedGuest) {
        await AdoptLiveHost();
        if (withEndedGuest) Holds.AddHolder("g1", "ended-guest");
        await Commands.ReleaseAsync(new("g1", "c2"));

        var r = await Commands.AdoptAsync(new("g2", "host", "c3"));

        await Assert.That(r.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Held);
        await Assert.That(r.Path).IsEqualTo(Holds.Find("g1")!.Path);

        var reloaded = new SharedWorkspaceHolds(Tmp.PathTo("state"), TimeProvider.System);
        await Assert.That(reloaded.Load()).IsTrue();
        await Assert.That(reloaded.Find("g1")!.FinalOutcome).IsEqualTo(SharedWorkspaceOutcomes.Released);
        await Assert.That(reloaded.FindByPath(HostTree)?.WorkspaceId).IsEqualTo("g2");
        await Assert.That(reloaded.Find("g2")!.Agents).IsEquivalentTo(["host"]);
        await Assert.That(reloaded.Find("g2")!.WorkspaceHeld).IsTrue();

        var retried = await Commands.ReleaseAsync(new("g1", "c4"));
        await Assert.That(retried.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Released);
        await Assert.That(Directory.Exists(HostTree)).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_released_hold_a_live_or_resumable_guest_still_holds_is_not_taken_over(bool live) {
        await AdoptLiveHost();
        Holds.AddHolder("g1", "guest");
        (live ? _agents.Live : _agents.Ledger)["guest"] = (HostTree, WorkLocation.Shared);
        await Commands.ReleaseAsync(new("g1", "c2"));

        var r = await Commands.AdoptAsync(new("g2", "host", "c3"));

        await Assert.That(r.Reason).IsEqualTo(SharedWorkspaceLaunchFailureCodes.PathAlreadyShared);
        await Assert.That(Holds.FindByPath(HostTree)?.WorkspaceId).IsEqualTo("g1");
        await Assert.That(Holds.Find("g2")).IsNull();
    }

    [Test]
    public async Task Release_with_a_live_guest_keeps_the_tree() {
        await AdoptLiveHost();
        Holds.RemoveHolder("host");
        Holds.AddHolder("g1", "guest");

        var r = await Commands.ReleaseAsync(new("g1", "c2"));

        await Assert.That(r.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Held);
        await Assert.That(Directory.Exists(HostTree)).IsTrue();
    }

    [Test]
    public async Task Release_of_a_clean_tree_removes_it_and_a_retry_answers_the_same() {
        await AdoptLiveHost();
        Holds.RemoveHolder("host");

        var first = await Commands.ReleaseAsync(new("g1", "c2"));
        var again = await Commands.ReleaseAsync(new("g1", "c3"));

        await Assert.That(first.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Released);
        await Assert.That(again.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Released);
        await Assert.That(Directory.Exists(HostTree)).IsFalse();
    }

    [Test]
    public async Task Release_keeps_uncommitted_work() {
        await AdoptLiveHost();
        Holds.RemoveHolder("host");
        File.WriteAllText(Path.Combine(HostTree, "draft.txt"), "unsaved");

        var r     = await Commands.ReleaseAsync(new("g1", "c2"));
        var again = await Commands.ReleaseAsync(new("g1", "c3"));

        await Assert.That(r.Outcome).IsEqualTo(SharedWorkspaceOutcomes.KeptUnsaved);
        await Assert.That(again.Outcome).IsEqualTo(SharedWorkspaceOutcomes.KeptUnsaved);
        await Assert.That(Directory.Exists(HostTree)).IsTrue();
    }

    [Test]
    public async Task Releasing_an_unknown_workspace_answers_unknown() =>
        await Assert.That((await Commands.ReleaseAsync(new("nope", "c1"))).Outcome).IsEqualTo(SharedWorkspaceOutcomes.Unknown);

    [Test]
    public async Task Re_adopting_a_kept_workspace_whose_host_still_holds_the_tree_re_arms_it() {
        await AdoptLiveHost();
        Holds.RemoveHolder("host");
        File.WriteAllText(Path.Combine(HostTree, "draft.txt"), "unsaved");
        await Commands.ReleaseAsync(new("g1", "c2"));

        var r = await Commands.AdoptAsync(new("g1", "host", "c3"));

        await Assert.That(r.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Held);
        await Assert.That(Holds.IsHeld(HostTree)).IsTrue();
        await Assert.That(Holds.Find("g1")!.FinalOutcome).IsNull();
    }

    [Test]
    public async Task Re_adopting_a_held_workspace_whose_tree_is_gone_is_refused() {
        await AdoptLiveHost();
        _repo.Do("worktree", "remove", "--force", HostTree);

        var r = await Commands.AdoptAsync(new("g1", "host", "c2"));

        await Assert.That(r.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Refused);
        await Assert.That(r.Reason).IsEqualTo(SharedWorkspaceLaunchFailureCodes.HostNotResumable);
    }

    /// <summary>An agent outside the hold that still runs in, or would resume in, the tree keeps it past the release.</summary>
    [Test]
    public async Task Release_keeps_a_tree_another_agent_still_names() {
        await AdoptLiveHost();
        Holds.RemoveHolder("host");
        _agents.Naming.Add(Holds.Find("g1")!.Path);

        var r = await Commands.ReleaseAsync(new("g1", "c2"));

        await Assert.That(r.Outcome).IsEqualTo(SharedWorkspaceOutcomes.Held);
        await Assert.That(Directory.Exists(HostTree)).IsTrue();
        await Assert.That(Holds.Find("g1")!.FinalOutcome).IsNull();
    }

    [Test]
    public async Task The_last_holder_leaving_a_released_workspace_removes_its_tree() {
        await AdoptLiveHost();
        await Commands.ReleaseAsync(new("g1", "c2"));

        var removed = await Commands.LeaveAsync("host");

        await Assert.That(removed).IsTrue();
        await Assert.That(Directory.Exists(HostTree)).IsFalse();
        await Assert.That(Holds.Find("g1")!.FinalOutcome).IsEqualTo(SharedWorkspaceOutcomes.Released);
    }

    /// <summary>A path below a repository's working tree is no worktree: git would answer for the repository around it.</summary>
    [Test]
    public async Task Removing_a_path_that_is_no_worktree_keeps_it() {
        var inside = Path.Combine(_repo.Path, "inside");
        Directory.CreateDirectory(inside);
        File.WriteAllText(Path.Combine(inside, "file.txt"), "x");

        var removal = await new WorktreeManager(new DaemonConfig(), NullLogger<WorktreeManager>.Instance, NoSnapshotBarrier.Instance, TimeProvider.System)
            .RemoveByPathAsync(inside);

        await Assert.That(removal.TreeRemoved).IsFalse();
        await Assert.That(removal.KeptBecause).IsEqualTo("not a git worktree");
        await Assert.That(Directory.Exists(inside)).IsTrue();
    }

    sealed class FakeHostAgents : IHostAgentWorktrees {
        public Dictionary<string, (string Path, WorkLocation Work)> Live   { get; } = [];
        public Dictionary<string, (string Path, WorkLocation Work)> Ledger { get; } = [];
        public HashSet<string>                                      Naming { get; } = [];

        public bool NamesWorktree(string path) => Naming.Contains(path);

        public bool MayStillRun(string agentId) => Live.ContainsKey(agentId) || Ledger.ContainsKey(agentId);

        public (string Path, WorkLocation Work)? LiveWorktreeOf(string agentId) =>
            Live.TryGetValue(agentId, out var w) ? w : null;

        public (string Path, WorkLocation Work)? LedgerWorktreeOf(string agentId) =>
            Ledger.TryGetValue(agentId, out var w) ? w : null;
    }
}
