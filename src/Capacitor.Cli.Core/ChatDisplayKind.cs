namespace Capacitor.Cli.Core;

/// Chat-display marks carried on an envelope's ToolKind. Distinct from AcpToolKind, which
/// classifies a tool call.
public static class ChatDisplayKind {
    public const string Shell = "shell";

    /// A subagent's final report handed back to the session that delegated to it.
    public const string AgentReport = "agent_report";

    /// Any other message one agent sent another inside the same session.
    public const string AgentMessage = "agent_message";

    /// The harness's record that a background subagent or command finished.
    public const string TaskNotification = "task_notification";

    /// The summary the harness carries into a compacted conversation.
    public const string CompactSummary = "compact_summary";

    /// Work something outside the session asked for: a CI event, a scheduled loop.
    /// The row's label rides in ToolName, which a system note does not otherwise use.
    public const string Trigger = "trigger";

    /// A message from another session. Its label rides in ToolName, as a trigger's does.
    public const string PeerSession = "peer_session";

    /// The harness's marker that the person stopped the agent mid-turn.
    public const string Interrupted = "interrupted";

    /// A user message the server recorded from a queued input the agent never received.
    public const string Undelivered = "undelivered";

    /// The divider where a group chat's main agent changes; the new main's vendor rides in ToolName.
    /// Display-only: never sent on a wire.
    public const string MainSwitch = "main_switch";

    /// The header naming which agent wrote a group chat reply; its label is the Text, its vendor rides in ToolName.
    /// Display-only: never sent on a wire.
    public const string ReplyAuthor = "reply_author";

    /// A group chat question to a guest, on a user message: the guest's label is in ToolResult, its vendor in ToolName.
    /// Display-only: never sent on a wire.
    public const string GuestAsk = "guest_ask";

    /// A guest's answer to a question, on an assistant message: the guest's label is in ToolResult, its vendor in ToolName,
    /// the turn it answers in ToolCallId, and SessionMode is read_only when the guest's vendor enforces a read-only answer.
    /// Display-only: never sent on a wire.
    public const string GuestAnswer = "guest_answer";
}
