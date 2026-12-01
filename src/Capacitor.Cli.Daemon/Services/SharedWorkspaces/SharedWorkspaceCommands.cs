using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.SharedWorkspaces;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Services.SharedWorkspaces;

/// <summary>The server's adopt and release of a group's shared worktree. Both are idempotent per workspace
/// id and run one at a time, so a release never removes a tree an adopt is taking.</summary>
internal sealed partial class SharedWorkspaceCommands(
        SharedWorkspaceHolds holds, IHostAgentWorktrees agents, WorktreeManager worktrees, ILogger logger) : IDisposable {
    readonly SemaphoreSlim _lane = new(1, 1);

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

    SharedWorkspaceResponse Adopt(AdoptSharedWorkspaceCommand cmd) {
        if (holds.Find(cmd.WorkspaceId) is { FinalOutcome: null } live)
            return Held(holds.Adopt(cmd.WorkspaceId, live.Path, cmd.HostAgentId));

        var host = agents.LiveWorktreeOf(cmd.HostAgentId) ?? agents.LedgerWorktreeOf(cmd.HostAgentId);
        if (host is not { } tree || !Directory.Exists(tree.Path))
            return Refused(SharedWorkspaceLaunchFailureCodes.HostNotResumable);

        // A borrowed or in-place host runs in the user's own checkout, which is never adopted.
        if (tree.Work is not (WorkLocation.OwnedWorktree or WorkLocation.Shared))
            return Refused(SharedWorkspaceLaunchFailureCodes.HostNotOwned);

        if (holds.FindByPath(tree.Path) is { } other && other.WorkspaceId != cmd.WorkspaceId)
            return Refused(SharedWorkspaceLaunchFailureCodes.PathAlreadyShared);

        var hold = holds.Adopt(cmd.WorkspaceId, tree.Path, cmd.HostAgentId);
        LogAdopted(logger, cmd.WorkspaceId, hold.Path);

        return Held(hold);
    }

    async Task<SharedWorkspaceResponse> ReleaseAsync(string workspaceId) {
        if (holds.ReleaseWorkspace(workspaceId) is not { } hold) return new(SharedWorkspaceOutcomes.Unknown, null, null);
        if (hold.FinalOutcome is { } outcome) return new(outcome, null, null);
        if (hold.Agents.Length > 0) return Held(hold);

        var removal = await worktrees.RemoveByPathAsync(hold.Path);
        var final   = removal.TreeRemoved ? SharedWorkspaceOutcomes.Released : SharedWorkspaceOutcomes.KeptUnsaved;
        if (removal.KeptBecause is { } why) LogKept(logger, workspaceId, hold.Path, why);

        holds.Finish(workspaceId, final);

        return new(final, null, null);
    }

    public void Dispose() => _lane.Dispose();

    static SharedWorkspaceResponse Held(SharedWorkspaceHold hold) => new(SharedWorkspaceOutcomes.Held, hold.Path, null);

    static SharedWorkspaceResponse Refused(string reason) => new(SharedWorkspaceOutcomes.Refused, null, reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Adopted {Path} as shared workspace {WorkspaceId}")]
    static partial void LogAdopted(ILogger logger, string workspaceId, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Released shared workspace {WorkspaceId} but kept {Path}: it holds {Reason}")]
    static partial void LogKept(ILogger logger, string workspaceId, string path, string reason);
}
