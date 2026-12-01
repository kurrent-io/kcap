using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.SharedWorkspaces;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Services.SharedWorkspaces;

/// <summary>Who holds a group's shared worktree: the server's adopt and release, idempotent per workspace id, and
/// the agents joining and leaving it. All of them run one at a time, so a tree is never removed while an adopt or a
/// launch is taking it.</summary>
internal sealed partial class SharedWorkspaceCommands(
        SharedWorkspaceHolds holds, IHostAgentWorktrees agents, WorktreeManager worktrees, ILogger logger) : IDisposable {
    readonly SemaphoreSlim _lane = new(1, 1);

    // Keyed by held path; touched only on the lane. Lost with the process, which leaves only a dangling link.
    readonly Dictionary<string, List<Action>> _treeCleanups = new(PathComparison.Comparer);

    public async Task<SharedWorkspaceResponse> AdoptAsync(AdoptSharedWorkspaceCommand cmd) {
        await _lane.WaitAsync();
        try {
            return Adopt(cmd);
        } finally {
            _lane.Release();
        }
    }

    public async Task<SharedWorkspaceResponse> ReleaseAsync(ReleaseSharedWorkspaceCommand cmd) {
        await _lane.WaitAsync();
        try {
            return await ReleaseAsync(cmd.WorkspaceId);
        } finally {
            _lane.Release();
        }
    }

    /// <summary>Makes the agent a holder of a held workspace, at the path the store records for it. A resumed session
    /// joins only the tree it was recorded in, <paramref name="resumedFrom"/>.</summary>
    public async Task<SharedWorkspaceJoin> JoinAsync(string agentId, SharedWorkspaceLaunch launch, string? resumedFrom = null) {
        await _lane.WaitAsync();
        try {
            if (holds.Find(launch.WorkspaceId) is not { FinalOutcome: null, WorkspaceHeld: true } hold || !Directory.Exists(hold.Path))
                return Refusal(SharedWorkspaceLaunchFailureCodes.Unknown, $"this daemon holds no workspace {launch.WorkspaceId}");

            if (!PathComparison.Equal(CanonicalPath.Resolve(launch.Path), hold.Path))
                return Refusal(SharedWorkspaceLaunchFailureCodes.Mismatch, $"workspace {launch.WorkspaceId} is held at another path");

            if (resumedFrom is not null && !PathComparison.Equal(CanonicalPath.Resolve(resumedFrom), hold.Path))
                return Refusal(SharedWorkspaceLaunchFailureCodes.Mismatch, $"the session was recorded outside workspace {launch.WorkspaceId}");

            holds.AddHolder(launch.WorkspaceId, agentId);

            return new(hold.Path, null);
        } finally {
            _lane.Release();
        }
    }

    /// <summary>Makes a resumed or continuing agent a holder of the live workspace at <paramref name="path"/>, the tree
    /// its entry was recorded in, released or not. A tree no live hold tracks is refused: nothing would keep or remove it.</summary>
    public async Task<SharedWorkspaceJoin> RejoinAsync(string agentId, string path) {
        await _lane.WaitAsync();
        try {
            if (holds.FindByPath(path) is not { } hold || !Directory.Exists(hold.Path))
                return Refusal(SharedWorkspaceLaunchFailureCodes.Unknown, "no workspace this daemon holds is at the recorded path");

            holds.AddHolder(hold.WorkspaceId, agentId);

            return new(hold.Path, null);
        } finally {
            _lane.Release();
        }
    }

    /// <summary>Ends the agent's part in any workspace, then runs <paramref name="teardown"/>. A released workspace
    /// whose last holder this was has its tree removed here instead, and the answer is whether it went.</summary>
    public async Task<bool?> LeaveAsync(string? agentId, Func<Task<bool?>>? teardown = null) {
        await _lane.WaitAsync();
        try {
            if (agentId is not null && holds.RemoveHolder(agentId) is { } abandoned)
                return await FinishAsync(abandoned) is { } outcome ? outcome == SharedWorkspaceOutcomes.Released : false;

            return teardown is null ? null : await teardown();
        } finally {
            _lane.Release();
        }
    }

    /// <summary>Runs <paramref name="cleanup"/> when the workspace holding <paramref name="path"/> is finished with,
    /// or now when nothing holds it.</summary>
    public async Task DeferTreeCleanupAsync(string path, Action cleanup) {
        await _lane.WaitAsync();
        try {
            if (holds.FindByPath(path) is { IsHeld: true } hold) {
                if (!_treeCleanups.TryGetValue(hold.Path, out var pending)) _treeCleanups[hold.Path] = pending = [];
                pending.Add(cleanup);
            } else {
                Run(cleanup, hold: null);
            }
        } finally {
            _lane.Release();
        }
    }

    SharedWorkspaceResponse Adopt(AdoptSharedWorkspaceCommand cmd) {
        if (holds.Find(cmd.WorkspaceId) is { FinalOutcome: null } live)
            return Directory.Exists(live.Path)
                ? Held(holds.Adopt(cmd.WorkspaceId, live.Path, cmd.HostAgentId))
                : Refused(SharedWorkspaceLaunchFailureCodes.HostNotResumable);

        var host = agents.LiveWorktreeOf(cmd.HostAgentId) ?? agents.LedgerWorktreeOf(cmd.HostAgentId);
        if (host is not { } tree || !Directory.Exists(tree.Path))
            return Refused(SharedWorkspaceLaunchFailureCodes.HostNotResumable);

        // A borrowed or in-place host runs in the user's own checkout, which is never adopted.
        if (tree.Work is not (WorkLocation.OwnedWorktree or WorkLocation.Shared))
            return Refused(SharedWorkspaceLaunchFailureCodes.HostNotOwned);

        if (holds.FindByPath(tree.Path) is { } other && other.WorkspaceId != cmd.WorkspaceId) {
            // A closed group's release leaves the tree held by its host; that host's next group takes it over.
            if (other.WorkspaceHeld || other.Agents.Any(a => a != cmd.HostAgentId && agents.MayStillRun(a))
             || holds.TakeOver(other.WorkspaceId, cmd.WorkspaceId, cmd.HostAgentId) is not { } taken)
                return Refused(SharedWorkspaceLaunchFailureCodes.PathAlreadyShared);

            LogTakenOver(logger, cmd.WorkspaceId, other.WorkspaceId, taken.Path);

            return Held(taken);
        }

        var hold = holds.Adopt(cmd.WorkspaceId, tree.Path, cmd.HostAgentId);
        LogAdopted(logger, cmd.WorkspaceId, hold.Path);

        return Held(hold);
    }

    async Task<SharedWorkspaceResponse> ReleaseAsync(string workspaceId) {
        if (holds.ReleaseWorkspace(workspaceId) is not { } hold) return new(SharedWorkspaceOutcomes.Unknown, null, null);
        if (hold.FinalOutcome is { } outcome) return new(outcome, null, null);
        if (hold.Agents.Length > 0) return Held(hold);

        return await FinishAsync(hold) is { } final ? new(final, null, null) : Held(hold);
    }

    /// <summary>Removes a released workspace's tree and records the outcome, unless an agent outside the hold still
    /// runs in it or would resume there: then null, and the hold stays for a retried release.</summary>
    async Task<string?> FinishAsync(SharedWorkspaceHold hold) {
        if (agents.NamesWorktree(hold.Path)) {
            LogStillNamed(logger, hold.WorkspaceId, hold.Path);

            return null;
        }

        var removal = await worktrees.RemoveByPathAsync(hold.Path);
        var final   = removal.TreeRemoved ? SharedWorkspaceOutcomes.Released : SharedWorkspaceOutcomes.KeptUnsaved;
        if (removal.KeptBecause is { } why) LogKept(logger, hold.WorkspaceId, hold.Path, why);

        holds.Finish(hold.WorkspaceId, final);

        if (_treeCleanups.Remove(hold.Path, out var pending))
            foreach (var cleanup in pending) Run(cleanup, hold);

        return final;
    }

    void Run(Action cleanup, SharedWorkspaceHold? hold) {
        try {
            cleanup();
        } catch (Exception ex) {
            LogTreeCleanupFailed(logger, ex, hold?.WorkspaceId ?? "-");
        }
    }

    public void Dispose() => _lane.Dispose();

    static SharedWorkspaceResponse Held(SharedWorkspaceHold hold) => new(SharedWorkspaceOutcomes.Held, hold.Path, null);

    static SharedWorkspaceResponse Refused(string reason) => new(SharedWorkspaceOutcomes.Refused, null, reason);

    static SharedWorkspaceJoin Refusal(string code, string detail) => new(null, $"{code}: {detail}");

    [LoggerMessage(Level = LogLevel.Information, Message = "Adopted {Path} as shared workspace {WorkspaceId}")]
    static partial void LogAdopted(ILogger logger, string workspaceId, string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Shared workspace {WorkspaceId} took over {Path} from released workspace {ReleasedId}")]
    static partial void LogTakenOver(ILogger logger, string workspaceId, string releasedId, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Released shared workspace {WorkspaceId} but kept {Path}: it holds {Reason}")]
    static partial void LogKept(ILogger logger, string workspaceId, string path, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Kept {Path} of released shared workspace {WorkspaceId}: another agent still runs or would resume there")]
    static partial void LogStillNamed(ILogger logger, string workspaceId, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A deferred cleanup of shared workspace {WorkspaceId} failed")]
    static partial void LogTreeCleanupFailed(ILogger logger, Exception ex, string workspaceId);
}
