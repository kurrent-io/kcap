using Capacitor.Cli.Core.Handoff;

namespace Capacitor.Cli.Daemon.Services;

public partial class WorktreeManager {
    /// <summary>The repository whose agent worktree <paramref name="worktreePath"/> was: only a path directly under an
    /// existing repository's <c>.capacitor/worktrees</c> is one the daemon may check out again. A link at either of
    /// those two would carry the checkout outside the repository, before anything authorizes where it lands.</summary>
    public static string? RestorableSource(string worktreePath) {
        var path = Path.TrimEndingDirectorySeparator(worktreePath);
        var root = Path.GetDirectoryName(path);
        var capacitor = Path.GetDirectoryName(root);
        var repo = Path.GetDirectoryName(capacitor);

        return repo is not null && Path.Combine(repo, ".capacitor", "worktrees", Path.GetFileName(path)) == path && Directory.Exists(repo)
            && !IsLink(capacitor!) && !IsLink(root!)
            ? repo
            : null;
    }

    /// <summary>Checks a gone agent worktree of <paramref name="repoPath"/> out again at <paramref name="worktreePath"/>, as a
    /// hand-off would: on <paramref name="branch"/> when it is a local branch no worktree has checked out, otherwise
    /// detached at the repository's HEAD, as resuming a session in one's own checkout finds whatever is there.</summary>
    public async Task<WorktreeInfo> RestoreAsync(string repoPath, string worktreePath, string? branch, CancellationToken ct) {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(worktreePath));

        // A directory deleted by hand stays registered, holding its branch and refusing an add at its path. Only that
        // one registration goes: a prune would clear every other stale one too. Absence is checked inside the gate, so a
        // checkout recreated meanwhile is not the one removed.
        await WithWorktreeMetadataGate(repoPath, time, () => Directory.Exists(worktreePath)
            ? Task.CompletedTask
            : RunGitBestEffort(repoPath, time, "worktree", "remove", "--force", worktreePath));

        if (!string.IsNullOrWhiteSpace(branch) && await IsValidRefNameAsync(repoPath, branch)
         && await ReadLocalBranchAsync(repoPath, branch) is { Tip: { } tip, CheckedOut: false }) {
            return await CreateHandoffAsync(repoPath, new(HandoffSource.Branch, HandoffCheckout.CheckoutBranch, tip, branch, HandoffDetachReason.None, tip), name, ct);
        }

        var head = (await RunGitCapture(repoPath, GitTimeout, time, true, "rev-parse", "HEAD")).Trim();
        return await CreateHandoffAsync(repoPath, new(HandoffSource.Branch, HandoffCheckout.Detached, head, branch, HandoffDetachReason.BranchAbsent, null), name, ct);
    }
}
