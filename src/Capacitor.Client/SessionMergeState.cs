using System.Collections.Frozen;
using Capacitor.Cli.Core;
using Capacitor.Remote.Models;
using static Capacitor.Client.SessionFieldSource;

namespace Capacitor.Client;

internal sealed record SessionMergeState {
    public static SessionMergeState Empty { get; } = new();

    public SessionMergeKind Kind { get; init; } = SessionMergeKind.RecordedOnly;
    public HostedSessionCheckout? Checkout { get; init; }
    public DateTime? HostedUntil { get; init; }
    public DateTime? FinishedUntil { get; init; }
    public bool HasRetention => Checkout is not null || HostedUntil is not null || FinishedUntil is not null;
    public DateTime? NextExpiry => HostedUntil is { } hosted && (FinishedUntil is null || hosted < FinishedUntil) ? hosted : FinishedUntil;

    static readonly FrozenDictionary<SessionMergeKind, (SessionFieldSource Status, SessionFieldSource Checkout,
            SessionFieldSource Branch, SessionFieldSource Owner, SessionFieldSource Activity, SessionFieldSource Access)> Sources =
        new Dictionary<SessionMergeKind, (SessionFieldSource, SessionFieldSource, SessionFieldSource, SessionFieldSource, SessionFieldSource, SessionFieldSource)> {
            [SessionMergeKind.HostedLocally]  = (HostedRow, HostedRow,        HostedThenListing,   Listing, Listing, HostedRow),
            [SessionMergeKind.HostedRemotely] = (HostedRow, HostedRow,        HostedThenListing,   Listing, Listing, HostedRow),
            [SessionMergeKind.HandingOver]    = (Listing,   RetainedCheckout, RetainedThenListing, Listing, Listing, Listing),
            [SessionMergeKind.FinishedHeld]   = (HeldEnd,   RetainedCheckout, RetainedThenListing, Listing, Listing, Listing),
            [SessionMergeKind.RecordedOnly]   = (Listing,   RetainedCheckout, RetainedThenListing, Listing, Listing, Listing),
            [SessionMergeKind.Restored]       = (Listing,   Listing,          Listing,             Listing, Listing, Listing),
        }.ToFrozenDictionary();

    public (SessionMergeState State, IReadOnlySet<string> KeptRows) Transition(
            IReadOnlyList<AgentRow> rows, RepoSessionDto? listing, bool localConnected, bool registryCurrent, DateTime now,
            bool observedFinished = false) {
        HashSet<string>? kept = null;
        var renewHosted = false;
        var liveLocal = false;
        var hasLocal = false;
        foreach (var row in rows) {
            var current = row.Origin == AgentOrigin.Local ? localConnected : registryCurrent;
            var rule = (listing is not null, row.Origin, current, row.Status, listing?.Status != "active") switch {
                (false, _, _, _, _) => (Keep: true, Renew: false, Resume: false),
                (true, _, false, _, true) => (Keep: false, Renew: false, Resume: false),
                (true, _, false, _, false) => (Keep: true, Renew: false, Resume: false),
                (true, AgentOrigin.Local, true, "Completed", _) => (Keep: false, Renew: false, Resume: false),
                (true, AgentOrigin.Local, true, "Failed", _) => (Keep: true, Renew: false, Resume: false),
                (true, AgentOrigin.Local, true, _, _) => (Keep: true, Renew: true, Resume: true),
                (true, AgentOrigin.Remote, true, AgentRow.DaemonDownStatus, _) => (Keep: true, Renew: false, Resume: false),
                (true, AgentOrigin.Remote, true, _, _) => (Keep: true, Renew: true, Resume: false),
                _ => (Keep: true, Renew: false, Resume: false),
            };
            if (rule.Keep) {
                (kept ??= new(StringComparer.Ordinal)).Add(row.Key);
                hasLocal |= row.Origin == AgentOrigin.Local;
            }
            // A session whose steering ends is still running in its terminal: there is no hand-over to bridge.
            renewHosted |= rule.Renew && !row.IsAttached;
            liveLocal |= rule.Resume;
        }
        var hostedUntil = renewHosted ? now + AgentDirectory.HandoverGrace : HostedUntil;
        var finishedUntil = observedFinished ? now + AgentDirectory.FinishedHold : FinishedUntil;
        if (liveLocal || listing is { Status: not "active" }) finishedUntil = null;
        var kind = hasLocal ? SessionMergeKind.HostedLocally
            : kept is { Count: > 0 } ? SessionMergeKind.HostedRemotely
            : finishedUntil > now && (listing is null || listing.Status == "active") ? SessionMergeKind.FinishedHeld
            : hostedUntil > now ? SessionMergeKind.HandingOver
            : Checkout is null && listing?.Cwd is { } cwd && GitRepository.AgentWorktreeOf(cwd) is not null ? SessionMergeKind.Restored
            : SessionMergeKind.RecordedOnly;
        return (this with { Kind = kind, HostedUntil = hostedUntil, FinishedUntil = finishedUntil }, kept ?? (IReadOnlySet<string>)FrozenSet<string>.Empty);
    }

    public SessionMergeState Expire(DateTime now) {
        var hosted = HostedUntil <= now ? null : HostedUntil;
        var finished = FinishedUntil <= now ? null : FinishedUntil;
        return hosted == HostedUntil && finished == FinishedUntil ? this : this with { HostedUntil = hosted, FinishedUntil = finished };
    }

    /// A daemon's own kcap id wins: the listing can still name the derived one until the launch's id reaches it.
    public AgentRow ProjectDaemon(AgentRow row, RepoSessionDto? listing, bool? ownerIsViewer) {
        if (listing is null) return row;
        var kind = row.Origin == AgentOrigin.Local ? SessionMergeKind.HostedLocally : SessionMergeKind.HostedRemotely;
        var projected = ApplyListing(WithListedCheckout(row, listing), listing, ownerIsViewer, kind);
        return projected with {
            KcapSessionId = row.KcapSessionId ?? AgentRow.ListedKcapSessionId(listing),
            ContinuesKcapSessionId = listing.ContinuesKcapSessionId,
            ListedSessionId = listing.SessionId,
        };
    }

    // Neither lane names an attached agent's worktree; the listing names its session's. The registry can name the
    // repository, and its checkout, without it, and that group stands. Both paths are on the daemon's machine, so they
    // compare exactly.
    static AgentRow WithListedCheckout(AgentRow row, RepoSessionDto listing) {
        if (!row.IsAttached) return row;

        var grouped = row.RepoGroupKey != RepoIdentity.NoRepository.Key;
        var (repoPath, worktreePath, repo) = AgentRow.ListedCheckout(listing);

        if (row.RepoPath is not null && grouped)
            return row.WorktreePath is null && worktreePath is not null && repoPath == row.RepoPath ? row with { WorktreePath = worktreePath } : row;

        return row with {
            RepoPath = repoPath, WorktreePath = worktreePath,
            RepoGroupKey = grouped ? row.RepoGroupKey : repo.Key, RepoGroupLabel = grouped ? row.RepoGroupLabel : repo.Label,
        };
    }

    public AgentRow ProjectServer(RepoSessionDto listing, bool? ownerIsViewer, DateTime now) {
        var fields = Sources[Kind];
        var shown = fields.Status == HeldEnd
            ? listing with { Status = "ended", EndedAt = listing.LastActivityAt } : listing;
        var row = AgentRow.FromServer(shown, HostedUntil > now);
        return ApplyListing(row, listing, ownerIsViewer, Kind);
    }

    AgentRow ApplyListing(AgentRow row, RepoSessionDto listing, bool? ownerIsViewer, SessionMergeKind kind) {
        var fields = Sources[kind];
        var retained = fields.Checkout == RetainedCheckout && listing.AccessLevel == "full" ? Checkout : null;
        if (retained is not null) row = retained.Apply(row);
        var branch = fields.Branch switch {
            HostedThenListing => row.Branch ?? listing.Branch,
            RetainedThenListing when retained is { BranchFromDaemon: true } => retained.Branch ?? row.Branch,
            RetainedThenListing when retained is not null => row.Branch ?? retained.Branch,
            _ => row.Branch,
        };
        return row with {
            OwnerUserId = fields.Owner == Listing ? listing.Owner?.UserId : row.OwnerUserId,
            OwnerName = fields.Owner == Listing ? listing.Owner?.DisplayName ?? listing.Owner?.Username : row.OwnerName,
            OwnerAvatarUrl = fields.Owner == Listing ? listing.Owner?.AvatarUrl : row.OwnerAvatarUrl,
            OwnerIsViewer = fields.Owner == Listing ? ownerIsViewer : row.OwnerIsViewer,
            LastActivityAt = fields.Activity == Listing ? listing.LastActivityAt.UtcDateTime : row.LastActivityAt,
            // A server that sends no session start leaves a remote row its registration time, which a
            // daemon reconnect moves past the session's start.
            CreatedAt = row is { Origin: AgentOrigin.Remote, CreatedAtIsSessionStart: false } ? listing.StartedAt.UtcDateTime : row.CreatedAt,
            AccessLevel = fields.Access == Listing ? listing.AccessLevel : row.AccessLevel,
            ListedPullRequests = listing.PullRequests,
            Branch = branch,
        };
    }
}
