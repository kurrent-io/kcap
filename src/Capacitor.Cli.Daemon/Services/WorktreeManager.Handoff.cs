using Capacitor.Cli.Core.Handoff;

namespace Capacitor.Cli.Daemon.Services;

public partial class WorktreeManager {
    static GitConfigOverride[] HandoffFetchConfig() =>
        [new("maintenance.auto", "false"), new("gc.auto", "0"), .. NoSubmoduleRecursion()];

    /// <summary>Reads origin and decides where a hand-off worktree starts, without creating anything but
    /// fetched refs. A branch is reported absent only when origin answers that it has no such branch.</summary>
    public async Task<HandoffResolution> ResolveHandoffStartAsync(string repoPath, HandoffTarget target, CancellationToken ct) {
        await ValidateHandoffTargetAsync(repoPath, target, ct);

        if (target is { HeadIsFork: true, PullRequestNumber: { } number }) {
            var pullRef = $"refs/kcap/handoff/pull-{number}";
            var fetched = await RunGitCaptureResult(repoPath, FetchTimeout, time, false, HandoffFetchConfig(),
                "fetch", "--no-write-fetch-head", "origin", $"+refs/pull/{number}/head:{pullRef}");
            if (fetched.ExitCode != 0) return FetchFailed(fetched);

            var head = (await RunGitCapture(repoPath, GitTimeout, time, true, "rev-parse", "--verify", $"{pullRef}^{{commit}}")).Trim();

            return new(new(HandoffSource.ForkPullRequest, HandoffCheckout.Detached, head, target.Branch, HandoffDetachReason.ForkHead, null), null);
        }

        ct.ThrowIfCancellationRequested();

        if (target.Branch is { Length: > 0 } branch) {
            // ls-remote exits 2 only when origin answered and has no matching ref.
            var listed = await RunGitCaptureResult(repoPath, FetchTimeout, time, false, [],
                "ls-remote", "--exit-code", "origin", $"refs/heads/{branch}");
            if (listed.ExitCode == 0) {
                var (sha, error) = await FetchOriginBranchAsync(repoPath, branch);

                return sha is null ? new(null, error) : new(await DecideBranchStartAsync(repoPath, branch, sha), null);
            }

            if (listed.ExitCode != 2) return FetchFailed(listed);
        }

        ct.ThrowIfCancellationRequested();

        var symref = await RunGitCaptureResult(repoPath, FetchTimeout, time, false, [], "ls-remote", "--symref", "origin", "HEAD");
        if (symref.ExitCode != 0) return FetchFailed(symref);

        const string prefix = "ref: refs/heads/";
        var defaultBranch = symref.Stdout.Split('\n')
            .Where(line => line.StartsWith(prefix, StringComparison.Ordinal))
            .Select(line => line[prefix.Length..].Split('\t')[0])
            .FirstOrDefault();
        if (string.IsNullOrEmpty(defaultBranch)) return new(null, "origin did not name its default branch");

        var (defaultSha, defaultError) = await FetchOriginBranchAsync(repoPath, defaultBranch);

        return defaultSha is null
            ? new(null, defaultError)
            : new(new(HandoffSource.DefaultBranch, HandoffCheckout.Detached, defaultSha, defaultBranch, HandoffDetachReason.BranchAbsent, null), null);
    }

    /// <summary>Decides the start <see cref="ResolveHandoffStartAsync"/> would, from the refs this checkout already
    /// holds of origin, without running anything that reaches it. Null when those refs cannot name a start:
    /// a branch missing from them may still be on origin, so it is never taken for an absent one.</summary>
    public async Task<HandoffStart?> ResolveLocalHandoffStartAsync(string repoPath, HandoffTarget target, CancellationToken ct) {
        await ValidateHandoffTargetAsync(repoPath, target, ct);

        if (target is { HeadIsFork: true, PullRequestNumber: { } number })
            return await ResolveCommitAsync(repoPath, $"refs/kcap/handoff/pull-{number}") is { } head
                ? new(HandoffSource.ForkPullRequest, HandoffCheckout.Detached, head, target.Branch, HandoffDetachReason.ForkHead, null)
                : null;

        if (target.Branch is not { Length: > 0 } branch
         || await ResolveCommitAsync(repoPath, $"refs/remotes/origin/{branch}") is not { } sha) return null;

        ct.ThrowIfCancellationRequested();

        return await DecideBranchStartAsync(repoPath, branch, sha, NoLazyFetch);
    }

    // A partial clone fetches a missing object on demand, which would reach origin from a read meant to stay local.
    static readonly KeyValuePair<string, string>[] NoLazyFetch = [new("GIT_NO_LAZY_FETCH", "1")];

    async Task ValidateHandoffTargetAsync(string repoPath, HandoffTarget target, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();

        if (target is { HeadIsFork: true, PullRequestNumber: null })
            throw new InvalidOperationException("invalid_handoff_target: a fork head needs its pull request number");
        if (target.Branch is { Length: > 0 } named && !await IsValidRefNameAsync(repoPath, named))
            throw new InvalidOperationException($"invalid_base_ref: {named}");
    }

    async Task<string?> ResolveCommitAsync(string repoPath, string refName) {
        var result = await RunGitCaptureResult(repoPath, GitTimeout, time, true, [], NoLazyFetch, "rev-parse", "--verify", "--quiet", $"{refName}^{{commit}}");

        return result.ExitCode == 0 && result.Stdout.Trim() is { Length: > 0 } sha ? sha : null;
    }

    /// <summary>True for the refusals <see cref="ResolveHandoffStartAsync"/> raises about the target itself,
    /// as opposed to a git failure while reading the repository.</summary>
    public static bool IsHandoffTargetRefusal(Exception ex) =>
        ex is ArgumentException
     || ex is InvalidOperationException { Message: var m }
     && (m.StartsWith("invalid_handoff_target:", StringComparison.Ordinal) || m.StartsWith("invalid_base_ref:", StringComparison.Ordinal));

    async Task<(string? Sha, string? Error)> FetchOriginBranchAsync(string repoPath, string branch) {
        var tracking = $"refs/remotes/origin/{branch}";
        var fetched = await RunGitCaptureResult(repoPath, FetchTimeout, time, false, HandoffFetchConfig(),
            "fetch", "--no-write-fetch-head", "origin", $"+refs/heads/{branch}:{tracking}");
        if (fetched.ExitCode != 0) return (null, FetchFailed(fetched).FetchError);

        return ((await RunGitCapture(repoPath, GitTimeout, time, true, "rev-parse", "--verify", $"{tracking}^{{commit}}")).Trim(), null);
    }

    async Task<HandoffStart> DecideBranchStartAsync(string repoPath, string branch, string sha, KeyValuePair<string, string>[]? environment = null) {
        var (local, elsewhere) = await ReadLocalBranchAsync(repoPath, branch);

        if (local is null)
            return new(HandoffSource.Branch, HandoffCheckout.CreateBranch, sha, branch, HandoffDetachReason.None, null);
        if (elsewhere)
            return new(HandoffSource.Branch, HandoffCheckout.Detached, sha, branch, HandoffDetachReason.CheckedOutElsewhere, local);
        if (local == sha)
            return new(HandoffSource.Branch, HandoffCheckout.CheckoutBranch, sha, branch, HandoffDetachReason.None, local);

        var ancestor = await RunGitCaptureResult(repoPath, GitTimeout, time, true, [], environment ?? [], "merge-base", "--is-ancestor", local, sha);

        return ancestor.ExitCode == 0
            ? new(HandoffSource.Branch, HandoffCheckout.FastForwardBranch, sha, branch, HandoffDetachReason.None, local)
            : new(HandoffSource.Branch, HandoffCheckout.Detached, sha, branch, HandoffDetachReason.LocalBranchDiverged, local);
    }

    /// <summary>The local branch tip and whether any worktree has it checked out, read together under the
    /// metadata gate so a concurrent <c>worktree add</c> cannot slip between them.</summary>
    async Task<(string? Tip, bool CheckedOut)> ReadLocalBranchAsync(string repoPath, string branch) {
        (string? Tip, bool CheckedOut) state = default;
        await WithWorktreeMetadataGate(repoPath, time, async () => state = await ReadLocalBranchUngatedAsync(repoPath, branch));

        return state;
    }

    async Task<(string? Tip, bool CheckedOut)> ReadLocalBranchUngatedAsync(string repoPath, string branch) {
        var tip    = await ResolveLocalBranchAsync(repoPath, branch);
        var listed = await RunGitCapture(repoPath, GitTimeout, time, true, "worktree", "list", "--porcelain");

        return (tip, listed.Split('\n').Any(line => line.Trim() == $"branch refs/heads/{branch}"));
    }

    /// <summary>Materialises a start from <see cref="ResolveHandoffStartAsync"/>. The local branch is
    /// re-read first and creation refuses with <c>handoff_start_changed</c> if it moved or was checked out
    /// since; a pre-existing branch is never owned, so no rollback or removal deletes it.</summary>
    public async Task<WorktreeInfo> CreateHandoffAsync(
            string repoPath, HandoffStart start, string? name = null, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        var pinned       = PinSource(repoPath);
        var worktreeRoot = Path.Combine(repoPath, ".capacitor", "worktrees");
        name ??= await PickWorktreeNameAsync(repoPath, worktreeRoot);
        var worktreePath = Path.Combine(worktreeRoot, name);
        var detached     = start.Checkout == HandoffCheckout.Detached;
        var branch       = detached ? "" : start.Branch ?? "";

        if (!detached && !await IsValidRefNameAsync(repoPath, branch))
            throw new InvalidOperationException($"invalid_base_ref: {branch}");

        var commonDir = await ResolvedCommonDirAsync(repoPath);
        RefuseIfSourceMoved(repoPath, pinned);
        Directory.CreateDirectory(worktreeRoot);
        await ExcludeWorktreeRootAsync(repoPath, pinned, commonDir);

        // Pinning the start under the worktree's own ref keeps a fork head out of the unsaved-work count,
        // and removal deletes it.
        var fetchedRef = FetchedRefFor(name);
        var created    = new WorktreeInfo(worktreePath, branch, repoPath, FetchedRef: fetchedRef) {
            OwnsBranch = start.Checkout == HandoffCheckout.CreateBranch,
        };
        var noHooks = NoBranchHooks();

        var registered = false;
        var pinTouched = false;
        string? previousPin = null;

        // Every rollback restores the pin this way, never through RemoveAsync, which would delete one a restore found there.
        async Task RollBackPinAsync() {
            if (pinTouched && await RepositoryStillAtAsync(repoPath, pinned, commonDir))
                await (previousPin is null
                    ? RunGitBestEffort(repoPath, time, "update-ref", "-d", fetchedRef, start.Sha)
                    : RunGitBestEffort(repoPath, time, "update-ref", fetchedRef, previousPin, start.Sha));
        }

        try {
            await WithWorktreeMetadataGate(repoPath, time, async () => {
                ct.ThrowIfCancellationRequested();
                if (!detached) {
                    var (tip, checkedOut) = await ReadLocalBranchUngatedAsync(repoPath, branch);
                    if (tip != start.LocalBranchSha) throw StartChanged($"{branch} is at {tip ?? "nothing"}, not {start.LocalBranchSha ?? "nothing"}");
                    if (checkedOut) throw StartChanged($"{branch} is checked out in another worktree");
                }

                await RefuseIfRepositoryMovedAsync(repoPath, pinned, commonDir);
                // A restore reuses the old worktree's name, so its pin may already be there; a rollback puts it back
                // only while the ref still holds this attempt's value.
                var pin = await RunGitCaptureResult(repoPath, GitTimeout, time, true, [], "rev-parse", "--verify", "--quiet", fetchedRef);
                if (pin.ExitCode == 0) previousPin = pin.Stdout.Trim();
                pinTouched = true;
                await RunGit(repoPath, GitTimeout, time, "update-ref", fetchedRef, start.Sha);
                await RefuseIfRepositoryMovedAsync(repoPath, pinned, commonDir);

                switch (start.Checkout) {
                    case HandoffCheckout.CreateBranch:
                        await RunGit(repoPath, GitTimeout, time, noHooks, "worktree", "add", "--no-checkout", "-b", branch, worktreePath, start.Sha);
                        registered = true;
                        break;
                    case HandoffCheckout.FastForwardBranch:
                        // Registered on the branch first: git then refuses any other checkout of it, which
                        // the gate cannot do for the user's own git, so the fast-forward moves no tree but ours.
                        await RunGit(repoPath, GitTimeout, time, noHooks, "worktree", "add", "--no-checkout", worktreePath, branch);
                        registered = true;
                        await RefuseIfRepositoryMovedAsync(repoPath, pinned, commonDir);
                        var moved = await RunGitCaptureResult(repoPath, GitTimeout, time, false, [],
                            "update-ref", $"refs/heads/{branch}", start.Sha, start.LocalBranchSha!);
                        if (moved.ExitCode != 0) throw StartChanged($"{branch} moved before it could be fast-forwarded");
                        break;
                    case HandoffCheckout.CheckoutBranch:
                        await RunGit(repoPath, GitTimeout, time, noHooks, "worktree", "add", "--no-checkout", worktreePath, branch);
                        registered = true;
                        break;
                    default:
                        await RunGit(repoPath, GitTimeout, time, noHooks, "worktree", "add", "--no-checkout", "--detach", worktreePath, start.Sha);
                        registered = true;
                        break;
                }
            });
        } catch {
            try {
                await RollBackUnlessMovedAsync(repoPath, pinned, commonDir, async () => {
                    if (registered)
                        await WithWorktreeMetadataGate(repoPath, time, async () => {
                            if (await RepositoryStillAtAsync(repoPath, pinned, commonDir))
                                await RunGitBestEffort(repoPath, time, "worktree", "remove", "--force", worktreePath);
                        });
                    await RollBackPinAsync();
                });
            } catch { /* keep the original failure */ }
            throw;
        }

        try {
            await StripOrRollBackAsync(created with { FetchedRef = null }, pinned, commonDir);
        } catch {
            try { await RollBackPinAsync(); } catch { /* keep the original failure */ }
            throw;
        }

        try {
            // Written directly: --set-upstream-to refuses a branch outside a single-branch clone's refspec.
            if (start.Checkout == HandoffCheckout.CreateBranch) {
                await RefuseIfRepositoryMovedAsync(repoPath, pinned, commonDir);
                await RunGit(repoPath, GitTimeout, time, "config", $"branch.{branch}.remote", "origin");
                await RefuseIfRepositoryMovedAsync(repoPath, pinned, commonDir);
                await RunGit(repoPath, GitTimeout, time, "config", $"branch.{branch}.merge", $"refs/heads/{branch}");
            }

            var head = (await RunGitCapture(worktreePath, GitTimeout, time, true, "rev-parse", "HEAD")).Trim();
            if (head != start.Sha) throw StartChanged($"the worktree is at {head}, not {start.Sha}");
        } catch {
            try {
                await RollBackUnlessMovedAsync(repoPath, pinned, commonDir, () => RemoveAsync(created with { FetchedRef = null }, time, keepUnsavedWork: false));
                await RollBackPinAsync();
            } catch { /* keep the original failure */ }
            throw;
        }

        return created;
    }

    public const int HandoffCommitCheckCap = 200;

    /// <summary>Checks the session's commits against the starting point. <paramref name="sessionCommits"/>
    /// null means they are unknown; <paramref name="mayHaveUnpushedWork"/> means the session may have left
    /// work that no commit list can show. A missing commit outranks any uncertainty. <paramref name="localOnly"/> keeps
    /// a partial clone from fetching a commit it lacks, which then reads as missing.</summary>
    public async Task<HandoffWork> CheckHandoffWorkAsync(
            string repoPath, string startSha, IReadOnlyList<string>? sessionCommits, bool mayHaveUnpushedWork,
            int checkCap = HandoffCommitCheckCap, bool localOnly = false, CancellationToken ct = default) {
        var missing     = new List<string>();
        var environment = localOnly ? NoLazyFetch : [];

        var reverted = false;

        // Each commit costs up to two git processes on the launch lane; the rest are left unconfirmed.
        foreach (var commit in (sessionCommits ?? []).Take(checkCap)) {
            ct.ThrowIfCancellationRequested();
            if (!IsFullSha(commit) || !await IsReachableAsync(commit)) missing.Add(commit);
            else if (await IsNamedByRevertAsync(commit)) reverted = true;
        }

        var uncapped     = sessionCommits is not null && sessionCommits.Count <= checkCap;
        var completeness = missing.Count > 0                                 ? HandoffCompleteness.PartlyMissing
                         : !uncapped || mayHaveUnpushedWork || reverted      ? HandoffCompleteness.Unconfirmed
                         :                                                     HandoffCompleteness.Complete;

        return new(completeness, missing);

        async Task<bool> IsReachableAsync(string commit) =>
            (await RunGitCaptureResult(repoPath, GitTimeout, time, true, [], environment, "merge-base", "--is-ancestor", commit, startSha)).ExitCode == 0;

        // A revert may itself have been reverted, so its message only makes the work unconfirmed.
        async Task<bool> IsNamedByRevertAsync(string commit) {
            var reverts = await RunGitCaptureResult(repoPath, GitTimeout, time, true, [], environment,
                "rev-list", "--count", "--fixed-strings", $"--grep=This reverts commit {commit}", $"{commit}..{startSha}");

            return reverts.ExitCode != 0 || reverts.Stdout.Trim() != "0";
        }
    }

    static bool IsFullSha(string value) => value.Length is 40 or 64 && value.All(char.IsAsciiHexDigitLower);

    static InvalidOperationException StartChanged(string why) => new($"handoff_start_changed: {why}");

    static HandoffResolution FetchFailed((int ExitCode, string Stdout, string Stderr) result) =>
        new(null, GitFailureDetail(result.Stderr, result.Stdout) is { Length: > 0 } detail ? detail : $"git exited {result.ExitCode}");
}
