using System.Text.Json;
using Capacitor.Client;

namespace Capacitor.Cli.Ide;

internal static class SessionRowMapping {
    /// <param name="localMachineId">This machine's id, which local and pending rows run on.</param>
    /// <param name="localDaemonName">The local daemon's name, which hosts local and pending rows.</param>
    public static SessionRow From(AgentRow row, string? localMachineId, string? localDaemonName) => new(
        Key: row.Key,
        Origin: Origin(row.Origin),
        Id: row.Id,
        SessionId: row.SessionId,
        Kind: Word(row.Kind),
        Vendor: row.Vendor,
        Status: Word(row.Status),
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
        OwnerIsViewer: row.OwnerIsViewer,
        DaemonName: IsLocal(row) ? localDaemonName : row.DaemonName,
        MachineId: IsLocal(row) ? localMachineId : row.Recording?.MachineId,
        AccountId: row.AccountId ?? row.Recording?.AccountId,
        AccountLabel: row.AccountLabel,
        PullRequests: row.ListedPullRequests?.Items is { } pulls
            ? [.. pulls.Select(pull => new SessionPullRequest(pull.Owner, pull.RepoName, pull.Number, pull.Url))]
            : null);

    static bool IsLocal(AgentRow row) => row.Origin is AgentOrigin.Local or AgentOrigin.Pending;

    // The services word kinds and statuses in PascalCase or lowercase; the wire's names are snake_case either way.
    static string Word(string value) => JsonNamingPolicy.SnakeCaseLower.ConvertName(value);

    static string Origin(AgentOrigin origin) => origin switch {
        AgentOrigin.Local   => "local",
        AgentOrigin.Remote  => "remote",
        AgentOrigin.Pending => "pending",
        AgentOrigin.Server  => "server",
        _                   => origin.ToString().ToLowerInvariant(),
    };

    // The services keep UTC instants in DateTime; an unspecified kind is read as UTC, not as local time.
    static DateTimeOffset Utc(DateTime value) =>
        new(value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
