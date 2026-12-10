using Capacitor.Cli.Core;
using Capacitor.Client;

namespace Capacitor.Cli.Ide;

internal static class SessionRowMapping {
    /// <param name="localMachineId">This machine's id, which local and pending rows run on.</param>
    /// <param name="localDaemonName">The local daemon's name, which hosts local and pending rows.</param>
    /// <param name="viewerIds">Every id the signed-in user goes by, empty until the server has said.</param>
    public static SessionRow From(AgentRow row, string? localMachineId, string? localDaemonName, IReadOnlySet<string> viewerIds) => new(
        Id: KcapId(row) ?? row.Key,
        Origin: Origin(row.Origin),
        AgentId: row.Origin == AgentOrigin.Server ? null : AgentId(row),
        SessionId: SessionId(row),
        Continues: row.ContinuesKcapSessionId,
        Kind: Kind(row.Kind),
        Vendor: row.Vendor,
        Status: Status(row.Status),
        Title: row.Title,
        Model: row.Model,
        Branch: row.Branch,
        RepoKey: row.RepoGroupKey,
        RepoLabel: row.RepoGroupLabel,
        WorktreePath: row.WorktreePath,
        CreatedAt: Utc(row.CreatedAt),
        LastActivityAt: row.LastActivityAt is { } lastActivity ? Utc(lastActivity) : null,
        EndedAt: row.EndedAt is { } ended ? Utc(ended) : null,
        AwaitingInput: row.AwaitingInput,
        LiveSubagents: row.LiveSubagents,
        IsStale: row.IsStale,
        // A failed local agent is not ended: it stays live because it needs the user.
        IsEnded: row.IsEndedSession || row is { Origin: AgentOrigin.Local, Status: "Completed" },
        IsTerminalSession: row.IsTerminalSession,
        OwnerUserId: row.OwnerUserId,
        OwnerName: row.OwnerName,
        OwnerIsViewer: OwnerIsViewer(row, viewerIds),
        DaemonName: IsLocal(row) ? localDaemonName : row.DaemonName,
        MachineId: IsLocal(row) ? localMachineId : row.Recording?.MachineId,
        AccountId: row.AccountId ?? row.Recording?.AccountId,
        AccountLabel: row.AccountLabel,
        PullRequests: row.ListedPullRequests?.Items is { } pulls
            ? [.. pulls.Select(pull => new SessionPullRequest(pull.Owner, pull.RepoName, pull.Number, pull.Url))]
            : null);

    /// <summary>The session's kcap id, once a daemon or the listing names it or its vendor id derives it.</summary>
    public static string? KcapId(AgentRow row) => row.KcapSessionId ?? KcapSessionIds.Derive(row.SessionId);

    /// <summary>The daemon spells a GUID agent id without dashes and the server with them; both name one agent.</summary>
    public static string AgentId(AgentRow row) => AgentIds.Normalize(row.Id) ?? row.Id;

    /// <summary>The vendor's session, spelled as the server lists it once it does.</summary>
    public static string? SessionId(AgentRow row) => row.ListedSessionId ?? SessionIds.Canonical(row.SessionId);

    /// <summary>A remote row the server has not listed names its owner but not whether that is the viewer.</summary>
    public static bool? OwnerIsViewer(AgentRow row, IReadOnlySet<string> viewerIds) =>
        row.OwnerIsViewer ?? (row.OwnerUserId is { } owner && viewerIds.Count > 0 ? viewerIds.Contains(owner) : null);

    public static bool IsLocal(AgentRow row) => row.Origin is AgentOrigin.Local or AgentOrigin.Pending;

    // A kind or status added later goes out as the services' own word.
    public static string Kind(string kind) => kind == "review-flow" ? "review_flow" : kind;

    public static string Status(string status) => status switch {
        "Starting"                 => "starting",
        "Running"                  => "running",
        "Idle"                     => "idle",
        "Completed"                => "completed",
        "Failed"                   => "failed",
        "Interrupted"              => "interrupted",
        "Resuming"                 => "resuming",
        AgentRow.DaemonDownStatus  => "daemon_down",
        AgentRow.ParkedStatus      => "parked",
        _                          => status,
    };

    public static string Origin(AgentOrigin origin) => origin switch {
        AgentOrigin.Local   => "local",
        AgentOrigin.Remote  => "remote",
        AgentOrigin.Pending => "pending",
        AgentOrigin.Server  => "server",
        _                   => origin.ToString().ToLowerInvariant(),
    };

    // The services keep UTC instants in DateTime; an unspecified kind is read as UTC, not as local time.
    public static DateTimeOffset Utc(DateTime value) =>
        new(value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
