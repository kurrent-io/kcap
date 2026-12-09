namespace Capacitor.Cli.Ide;

/// <param name="Id">The agent's id, the same on every lane, and what <c>removes</c> name. A GUID id goes out without dashes.</param>
/// <param name="Session">The kcap id of the session the agent runs, as <c>sessions/1</c> names it; absent until a daemon or
/// the server names it.</param>
/// <param name="Origin"><c>local</c>, <c>remote</c> or <c>pending</c>; it may change under the same id.</param>
/// <param name="Status">The <c>sessions/1</c> vocabulary.</param>
/// <param name="Attention">The one verdict a client shows: <c>failed</c>, <c>daemon_down</c>, <c>answer</c>, <c>needs_you</c>,
/// <c>interrupted</c>, <c>starting</c>, <c>resuming</c>, <c>working</c>, <c>idle</c>, <c>parked</c>, <c>stale</c>, <c>done</c>
/// or <c>other</c>, the first that holds. A pending permission or question is not on this stream, so <c>answer</c> never
/// comes from it, and <c>needs_you</c> only from a usage-limit question or a terminal dialog.</param>
/// <param name="TerminalInput">Whether the agent's terminal takes typing from this viewer.</param>
/// <param name="ViewerRights">Absent where the server has agent privileges off.</param>
/// <param name="WakeUps">Soonest first. Absent when none are pending, and on an agent whose wake-ups the server lists only to
/// another user.</param>
internal sealed record AgentEntry(
    string Id,
    string? Session,
    string Origin,
    string? SessionId,
    string Kind,
    string Vendor,
    string Status,
    string Attention,
    string? LaunchStage,
    string? Title,
    string? Model,
    string? Branch,
    string RepoKey,
    string RepoLabel,
    string? WorktreePath,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastActivityAt,
    bool? AwaitingInput,
    int? LiveSubagents,
    string? Interruption,
    AgentUsageLimit? UsageLimit,
    AgentTerminalDialog? TerminalDialog,
    bool TerminalInput,
    string? OwnerUserId,
    string? OwnerName,
    bool? OwnerIsViewer,
    string? DaemonName,
    string? MachineId,
    string? AccountId,
    string? AccountLabel,
    AgentViewerRights? ViewerRights,
    AgentWakeUp[]? WakeUps);
