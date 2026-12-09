using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Client;

/// Whether an agent is working, waiting on the user, or needs them: the rules every client reads an agent by.
public static class AgentAttention {
    /// Whether the user can type at this kind, mirroring the daemon's AcceptsTypedInput: a PR-review
    /// agent is a dialogue, a flow participant is not, and an unrecognised kind fails safe as read-only.
    public static bool AcceptsTypedInput(string kind) => kind is "agent" or "review";

    /// The daemon's finished-turn verdict, for an agent the user can answer: a flow participant
    /// between rounds waits on the flow, so nothing here may describe it as waiting on the user.
    public static bool WaitsOnUser(AgentStatusDto dto) => WaitsOnUser(dto.Kind, dto.AwaitingInput);

    public static bool WaitsOnUser(AgentRow row) => WaitsOnUser(row.Kind, row.AwaitingInput);

    /// Failed, waiting on the user, a usage-limit question, or a terminal dialog. A pending
    /// permission is the other source.
    public static bool NeedsAttention(AgentStatusDto dto) =>
        NeedsAttention(dto.Status, WaitsOnUser(dto), dto.UsageLimit, dto.TerminalDialog);

    public static bool NeedsAttention(AgentRow row) =>
        NeedsAttention(row.Status, WaitsOnUser(row), row.UsageLimit, row.TerminalDialog);

    /// Running and mid-turn. Background subagents and commands leave a waiting agent idle: it takes a
    /// message, and work that hangs for days cannot pass for a busy agent.
    public static bool IsWorking(string status, bool? awaitingInput) =>
        status == "Running" && awaitingInput == false;

    static bool WaitsOnUser(string kind, bool? awaitingInput) => awaitingInput == true && AcceptsTypedInput(kind);

    static bool NeedsAttention(string status, bool waitsOnUser, UsageLimitNoticeDto? usageLimit, TerminalDialogDto? terminalDialog) =>
        status is "Failed" or "Interrupted" || waitsOnUser || UsageLimitNoticeDto.IsQuestion(usageLimit) || terminalDialog is not null;
}
