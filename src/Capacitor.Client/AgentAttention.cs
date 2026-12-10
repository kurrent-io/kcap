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

    /// First match wins, so two surfaces cannot draw different marks for the same facts. <paramref name="pending"/> is a
    /// permission request waiting on the user. <paramref name="stale"/> is the server's idle flag, which outranks only the
    /// bare "Running" that claims nothing about the turn: anything the daemon actually reported is still shown.
    public static AgentStatusKind KindOf(
            string status, bool? awaitingInput, bool waitsOnUser, bool pending, bool answerExpected, bool usageLimitQuestion,
            bool terminalDialog, bool stale) =>
        status == "Failed" ? AgentStatusKind.Failed
        // Nothing else the row says can be acted on while no daemon runs it.
        : status == AgentRow.DaemonDownStatus ? AgentStatusKind.DaemonDown
        : answerExpected ? AgentStatusKind.Answer
        : pending || usageLimitQuestion || terminalDialog ? AgentStatusKind.NeedsYou
        : status == "Interrupted" ? AgentStatusKind.Interrupted
        : status == "Starting" ? AgentStatusKind.Starting
        : status == "Resuming" ? AgentStatusKind.Resuming
        : IsWorking(status, awaitingInput) ? AgentStatusKind.Working
        : waitsOnUser || status == "Idle" ? AgentStatusKind.Idle
        : status == AgentRow.ParkedStatus ? AgentStatusKind.Parked
        : stale && status == "Running" ? AgentStatusKind.Stale
        : status == "Completed" ? AgentStatusKind.Done
        : AgentStatusKind.Other;

    /// A pending permission and an expected answer are not on the row, so the caller says whether either applies.
    public static AgentStatusKind KindOf(AgentRow row, bool pending = false, bool answerExpected = false) =>
        KindOf(row.Status, row.AwaitingInput, WaitsOnUser(row), pending, answerExpected, UsageLimitNoticeDto.IsQuestion(row.UsageLimit),
            row.TerminalDialog is not null, row.IsStale);

    static bool WaitsOnUser(string kind, bool? awaitingInput) => awaitingInput == true && AcceptsTypedInput(kind);

    static bool NeedsAttention(string status, bool waitsOnUser, UsageLimitNoticeDto? usageLimit, TerminalDialogDto? terminalDialog) =>
        status is "Failed" or "Interrupted" || waitsOnUser || UsageLimitNoticeDto.IsQuestion(usageLimit) || terminalDialog is not null;
}
