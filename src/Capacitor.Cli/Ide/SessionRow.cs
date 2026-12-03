namespace Capacitor.Cli.Ide;

/// <param name="Origin"><c>local</c>, <c>remote</c>, <c>pending</c> or <c>server</c>.</param>
/// <param name="Kind"><c>agent</c>, <c>review</c>, <c>review_flow</c>, <c>attached</c> or <c>session</c>, or a kind the
/// services added since.</param>
/// <param name="Status"><c>starting</c>, <c>running</c>, <c>idle</c>, <c>completed</c>, <c>failed</c>, <c>interrupted</c>,
/// <c>resuming</c>, <c>daemon_down</c> or <c>parked</c>, or a status the services added since. Whether the session has
/// ended is <paramref name="IsEnded"/>.</param>
/// <param name="RepoKey">The repository's identity, the same wherever it is checked out; <paramref name="RepoLabel"/> is
/// display text.</param>
/// <param name="DaemonName">With <paramref name="OwnerUserId"/>, or the viewer for a local row, the daemon's key.</param>
/// <param name="MachineId">The machine a local or pending row runs on, or a server row was recorded on.</param>
/// <param name="PullRequests">Absent when the server withholds them or has not listed the session.</param>
/// <param name="CreatedAt">Times serialize as ISO 8601 UTC.</param>
internal sealed record SessionRow(
    string Key,
    string Origin,
    string Id,
    string? SessionId,
    string Kind,
    string Vendor,
    string Status,
    string? Title,
    string? Model,
    string? Branch,
    string RepoKey,
    string RepoLabel,
    string? WorktreePath,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastActivityAt,
    DateTimeOffset? EndedAt,
    bool? AwaitingInput,
    int? LiveSubagents,
    bool IsStale,
    bool IsEnded,
    bool IsTerminalSession,
    string? OwnerUserId,
    string? OwnerName,
    bool? OwnerIsViewer,
    string? DaemonName,
    string? MachineId,
    string? AccountId,
    string? AccountLabel,
    SessionPullRequest[]? PullRequests) {
    // A record compares arrays by reference, and the host sends a row only when it differs from the one last sent.
    public bool Equals(SessionRow? other) =>
        other is not null
        && Key == other.Key && Origin == other.Origin && Id == other.Id && SessionId == other.SessionId && Kind == other.Kind
        && Vendor == other.Vendor && Status == other.Status && Title == other.Title && Model == other.Model && Branch == other.Branch
        && RepoKey == other.RepoKey && RepoLabel == other.RepoLabel && WorktreePath == other.WorktreePath
        && CreatedAt == other.CreatedAt && LastActivityAt == other.LastActivityAt && EndedAt == other.EndedAt
        && AwaitingInput == other.AwaitingInput && LiveSubagents == other.LiveSubagents && IsStale == other.IsStale
        && IsEnded == other.IsEnded && IsTerminalSession == other.IsTerminalSession && OwnerUserId == other.OwnerUserId
        && OwnerName == other.OwnerName && OwnerIsViewer == other.OwnerIsViewer && DaemonName == other.DaemonName
        && MachineId == other.MachineId && AccountId == other.AccountId && AccountLabel == other.AccountLabel
        && (PullRequests is null ? other.PullRequests is null : other.PullRequests is not null && PullRequests.SequenceEqual(other.PullRequests));

    public override int GetHashCode() => HashCode.Combine(Key, Status, Title, LastActivityAt);
}
