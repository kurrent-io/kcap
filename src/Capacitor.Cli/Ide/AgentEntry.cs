namespace Capacitor.Cli.Ide;

/// <param name="Id">The agent's id, the same on every lane, and what <c>removes</c> name. A GUID id goes out without dashes.</param>
/// <param name="Session">The kcap id of the session the agent runs, as <c>sessions/1</c> names it; absent until a daemon or
/// the server names it.</param>
/// <param name="Origin"><c>local</c>, <c>remote</c> or <c>pending</c>; it may change under the same id.</param>
/// <param name="Status">The <c>sessions/1</c> vocabulary.</param>
/// <param name="Attention">The one verdict a client shows: <c>failed</c>, <c>daemon_down</c>, <c>answer</c>, <c>needs_you</c>,
/// <c>interrupted</c>, <c>starting</c>, <c>resuming</c>, <c>working</c>, <c>idle</c>, <c>parked</c>, <c>stale</c>, <c>done</c>
/// or <c>other</c>, the first that holds.</param>
/// <param name="TerminalInput">Whether the agent's terminal takes typing from this viewer.</param>
/// <param name="ViewerRights">Absent where the server has agent privileges off.</param>
/// <param name="WakeUps">Soonest first. Absent when none are pending, and on an agent whose wake-ups the server lists only to
/// another user.</param>
/// <param name="Interrupts">Oldest first. Absent when the agent is waiting on none.</param>
/// <param name="Queue">What the server holds for the agent's next turns, in its order, while the subscription shows it;
/// absent when it holds nothing. A message the server accepted shows here once it is queued.</param>
/// <param name="Held">Messages held for the owner's approval, in the server's order, listed to the owner and to each
/// message's sender; absent when there are none, none this viewer may see, or while they are read again after the
/// viewer's access changed.</param>
/// <param name="LaunchFailure">Why a launch failed, on the entry that stands for it, whose status is then <c>failed</c>.</param>
/// <param name="Takes">What a client may offer to send it besides a message.</param>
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
    AgentWakeUp[]? WakeUps,
    AgentInterrupt[]? Interrupts,
    AgentQueuedMessage[]? Queue = null,
    AgentHeldMessage[]? Held = null,
    AgentLaunchFailure? LaunchFailure = null,
    AgentTakes? Takes = null);
