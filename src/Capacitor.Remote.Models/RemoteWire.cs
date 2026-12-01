namespace Capacitor.Remote.Models;

/// Hub methods a UI client invokes. SignalR JSON does not backfill missing trailing arguments,
/// so every method's arity is frozen — new capability means a NEW method taking one record.
public static class HubMethods {
    public const string GetConnectedDaemons    = "GetConnectedDaemons";
    public const string RequestLaunchAgentV2   = "RequestLaunchAgentV2";
    public const string RequestStopAgent       = "RequestStopAgent";
    public const string SendUserInput          = "SendUserInput";
    public const string DiscardQueuedInput     = "DiscardQueuedInput";
    public const string SendSpecialKey         = "SendSpecialKey";
    public const string SendTerminalInput      = "SendTerminalInput";
    public const string SubscribeToTerminal    = "SubscribeToTerminal";
    public const string UnsubscribeFromTerminal = "UnsubscribeFromTerminal";
    public const string RequestResizeTerminal  = "RequestResizeTerminal";
    public const string ReleaseResizeTerminal  = "ReleaseResizeTerminal";
    public const string SubscribeToChat        = "SubscribeToChat";
    public const string UnsubscribeFromChat    = "UnsubscribeFromChat";
    public const string RegisterSessionAccessWatch = "RegisterSessionAccessWatch";
    public const string GetDaemonAccounts      = "GetDaemonAccounts";
    public const string GetLaunchFeatures      = "GetLaunchFeatures";
    /// Asks for AgentActivityChanged on this connection until it closes.
    public const string WatchAgentActivity     = "WatchAgentActivity";
    public const string SubscribeToGroupChat   = "SubscribeToGroupChat";
    public const string UnsubscribeFromGroupChat = "UnsubscribeFromGroupChat";
}

/// Server → UI-client pushes. Org-wide ones arrive with no join call; the rest follow the join or
/// subscribe they belong to. The app registers a handler for every one, whether it uses it or not.
public static class HubBroadcasts {
    public const string AgentInstancesChanged  = "AgentInstancesChanged";
    /// Some live agent's tool call, turn, plan or review moved. Names no agent: the agent list says what.
    public const string AgentActivityChanged   = "AgentActivityChanged";
    public const string DaemonsChanged         = "DaemonsChanged";
    public const string LaunchFailed           = "LaunchFailed";
    public const string PermissionPending      = "PermissionPending";
    public const string PermissionResponded    = "PermissionResponded";
    public const string PermissionRequested    = "PermissionRequested";
    public const string AcpElicitationRequested = "AcpElicitationRequested";
    public const string PendingInputChanged    = "PendingInputChanged";
    public const string TerminalOutput         = "TerminalOutput";
    public const string TerminalDimensions     = "TerminalDimensions";
    public const string SessionTitleChanged    = "SessionTitleChanged";
    public const string ActiveSessionAdded     = "ActiveSessionAdded";
    public const string ActiveSessionChanged   = "ActiveSessionChanged";
    public const string ActiveSessionRemoved   = "ActiveSessionRemoved";
    public const string SessionDeleted         = "SessionDeleted";
    public const string SessionEvalCompleted   = "SessionEvalCompleted";
    public const string SessionWhatsDoneGenerated = "SessionWhatsDoneGenerated";
    public const string SubagentAdopted        = "SubagentAdopted";
    public const string FlowsChanged           = "FlowsChanged";
    public const string WorkItemsChanged       = "WorkItemsChanged";
    public const string ProjectsChanged        = "ProjectsChanged";
    public const string WelcomeStateChanged    = "WelcomeStateChanged";
    public const string SessionAccessChanged   = "SessionAccessChanged";
    public const string RawStreamAccessRevoked = "RawStreamAccessRevoked";
    public const string DaemonAccountsChanged  = "DaemonAccountsChanged";
    public const string HeldMessagesChanged    = "HeldMessagesChanged";
    public const string NotificationsChanged   = "NotificationsChanged";
    public const string GroupChatChanged       = "GroupChatChanged";
}

public static class ApiRoutes {
    public const string AgentInstances = "api/agent-instances";
    public const string Daemons        = "api/daemons";
    public const string ModelOptions   = "api/agents/model-options";
    public const string SessionOwners  = "api/sessions/owners";
    public static string SessionListing(string state, string? owner, int limit, int offset) =>
        $"api/sessions/listing?state={state}&limit={limit}&offset={offset}"
        + (owner is null ? "" : $"&owner={Uri.EscapeDataString(owner)}");
    /// One session by id, shaped as the listing shapes it. A server that predates the filter ignores it and answers
    /// its newest session instead.
    public static string SessionById(string sessionId) =>
        $"api/sessions/listing?state=all&session_id={Uri.EscapeDataString(sessionId)}&limit=1";
    public static string LaunchFailure(string agentId) =>
        $"api/agents/{Uri.EscapeDataString(agentId)}/launch-failure";
    public static string SessionHandoffContext(string sessionId) =>
        $"api/sessions/{Uri.EscapeDataString(sessionId)}/handoff-context";
    public static string Search(string query, string mode, int limit) =>
        $"api/search?q={Uri.EscapeDataString(query)}&mode={mode}&limit={limit}";
    public static string SessionSummary(string sessionId) =>
        $"api/sessions/{Uri.EscapeDataString(sessionId)}/summary";
    /// from is a count of events already received, which is the next event number on a stream the
    /// server has not truncated.
    public static string SessionEvents(string sessionId, long from) =>
        $"api/sessions/{Uri.EscapeDataString(sessionId)}/events?from={from}";
    public static string SubagentEvents(string sessionId, string agentId, long from) =>
        $"api/sessions/{Uri.EscapeDataString(sessionId)}/agents/{Uri.EscapeDataString(agentId)}/events?from={from}";
    /// The server caps limit at 1000.
    public static string SessionEvents(string sessionId, long from, int limit) =>
        $"{SessionEvents(sessionId, from)}&limit={limit}";
    /// The last tail events, never before from; the server caps tail at 1000.
    public static string SessionEventsTail(string sessionId, long from, int tail) =>
        $"{SessionEvents(sessionId, from)}&tail={tail}";
    public static string SessionPendingInterrupts(string sessionId) =>
        $"api/sessions/{Uri.EscapeDataString(sessionId)}/interrupts/pending";
    public static string PermissionResponse(string sessionId, string requestId) =>
        $"api/sessions/{Uri.EscapeDataString(sessionId)}/permission-response/{Uri.EscapeDataString(requestId)}";
    public static string HeldMessages(string agentId) =>
        $"api/agents/{Uri.EscapeDataString(agentId)}/held-messages";
    /// decision is approve, reject or withdraw.
    public static string HeldMessageDecision(string agentId, Guid dispatchId, string decision) =>
        $"{HeldMessages(agentId)}/{dispatchId}/{decision}";
    public static string NextWorkSnapshot(string? repoHash) =>
        repoHash is null ? "api/next-work/snapshot" : $"api/next-work/snapshot?repo_hash={Uri.EscapeDataString(repoHash)}";
    public const string NextWorkDismissals       = "api/next-work/dismissals";
    public const string NextWorkLaunchPrepare    = "api/next-work/launch/prepare";
    public const string NextWorkLaunch           = "api/next-work/launch";
    public const string LooseEndClose            = "api/loose-ends/close";
    public const string LooseEndDefer            = "api/loose-ends/defer";
    /// The server caps limit at 200.
    public static string Notifications(int limit) => $"api/notifications?limit={limit}";
    public const string NotificationsUnreadCount = "api/notifications/unread-count";
    public const string NotificationsReadAll     = "api/notifications/read-all";
    public const string NotificationsDismissAll  = "api/notifications/dismiss-all";
    public const string NotificationPrefs        = "api/notifications/prefs";
    /// action is read, dismiss or answer.
    public static string Notification(string logicalId, string action) =>
        $"api/notifications/{Uri.EscapeDataString(logicalId)}/{action}";
    public static string NotificationPref(string type) => $"{NotificationPrefs}/{Uri.EscapeDataString(type)}";
    public const string UserSurfaces             = "api/users/me/surfaces";
    public const string PassControls             = "api/passes/controls";
    public const string PassAgentOptOut          = "api/passes/agent-opt-out";
    public static string PassMute(string senderId) => $"api/passes/mutes/{Uri.EscapeDataString(senderId)}";
    public const string GroupChats = "api/group-chats";
    public static string GroupChat(string groupId) => $"{GroupChats}/{Uri.EscapeDataString(groupId)}";
    public static string GroupChatParticipants(string groupId) => $"{GroupChat(groupId)}/participants";
    public static string GroupChatParticipant(string groupId, string participantId) =>
        $"{GroupChatParticipants(groupId)}/{Uri.EscapeDataString(participantId)}";
    public static string GroupChatMain(string groupId) => $"{GroupChat(groupId)}/main";
    public static string GroupChatMessages(string groupId) => $"{GroupChat(groupId)}/messages";
    public static string GroupChatTurnCancel(string groupId, Guid turnId) => $"{GroupChat(groupId)}/turns/{turnId}/cancel";
    public static string GroupChatTurnAcceptOutput(string groupId, Guid turnId) => $"{GroupChat(groupId)}/turns/{turnId}/accept-output";
    public static string GroupChatTurnRetry(string groupId, Guid turnId) => $"{GroupChat(groupId)}/turns/{turnId}/retry";
    public static string GroupChatClose(string groupId) => $"{GroupChat(groupId)}/close";
    /// The server caps limit at 200.
    public static string GroupChatEntries(string groupId, string? after, int limit) =>
        $"{GroupChat(groupId)}/entries?"
        + (after is null ? "" : $"after={Uri.EscapeDataString(after)}&")
        + $"limit={limit}";
}

/// Named keys understood by the daemon; wheel reports use TerminalScrollKey.
public static class SpecialKeys {
    public const string Escape = "Escape";
    public const string Tab = "Tab";
    public const string Enter = "Enter";
    public const string CtrlC = "CtrlC";
    public const string ArrowUp = "ArrowUp";
    public const string ArrowDown = "ArrowDown";
    public const string ShiftTab = "ShiftTab";
    public static readonly string[] All = [Escape, Tab, Enter, CtrlC, ArrowUp, ArrowDown, ShiftTab];
}

/// Literal tokens compared against wire values.
public static class WireTokens {
    /// LaunchFailed reason prefix for a consent-gate denial on the target machine.
    public const string LaunchDeniedByOwnerPrefix = "launch_denied_by_owner";
    /// LaunchFailed reason for a launch its owner stopped before the agent registered.
    public const string LaunchCancelled = "launch_cancelled";
    /// HubException message fragment for a session the caller may not see.
    public const string SessionNotVisible = "Session not visible to caller";
    /// HubException message for a transient post-admit re-check fault; retryable, never a denial.
    public const string SessionAccessRecheckFailed = "Session access recheck failed; retry";
    /// HubException message for a stream subscribe the caller may not make.
    public const string StreamNotAuthorized = "Not authorized to subscribe to this stream.";
    /// HubException message fragment refusing input while a question the sender may not answer waits on the
    /// agent. It also carries SessionNotVisible, so it arrives as a denial.
    public const string QuestionPending = "the agent is waiting on a question you can't answer";
    /// HubException message for a group the caller may not read, a missing one, or a server without group chat.
    public const string GroupChatNotFound = "Group chat not found.";
    /// Stored-event metadata key whose value, the grant id, marks an event ingested from injected history.
    public const string InjectedHistoryKey = "$injectedHistory";
    /// held-message route error code for a decision the open question blocks.
    public const string HeldQuestionPending = "question_pending";

    public static bool IsQuestionPending(string? message) =>
        message is not null && message.Contains(QuestionPending, StringComparison.Ordinal);
}

/// Behaviors the permission-response route accepts.
public static class PermissionBehaviors {
    public const string Allow = "allow";
    public const string Deny = "deny";
    public const string Answered = "answered";
}

/// Stream names the hub's raw subscription takes. The server keys a session's stream by its
/// canonical id — a GUID without dashes, any other id as given — so the same rule applies here
/// or the subscribe names a stream that does not exist.
public static class StreamNames {
    public static string AgentSession(string sessionId) => $"AgentSession-{CanonicalSessionId(sessionId)}";

    public static string CanonicalSessionId(string sessionId) =>
        Guid.TryParse(sessionId, out var guid) ? guid.ToString("N") : sessionId;
}
