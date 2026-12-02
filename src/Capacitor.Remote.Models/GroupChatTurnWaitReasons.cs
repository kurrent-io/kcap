namespace Capacitor.Remote.Models;

/// Why a waiting group turn has not been sent after 20 s.
public static class GroupChatTurnWaitReasons {
    public const string AgentBusy = "agent_busy";
    public const string QuestionOpen = "question_open";
    public const string DaemonOffline = "daemon_offline";
    /// Behind another turn of the group, which the server drives one at a time.
    public const string Queued = "queued";
}
