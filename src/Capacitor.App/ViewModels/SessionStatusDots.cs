using Capacitor.App.Services;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.App.ViewModels;

/// The one session status every surface reads: a single kind, word, and tip.
public static class SessionStatusDots {
    /// The daemon forgets a subagent at every pause, and a transcript hears of one a read later,
    /// or never where its feed cannot be read, so a session runs what either source still sees.
    public static int LiveSubagents(int? daemon, RunningWork work) => Math.Max(daemon ?? 0, work.Subagents);

    public static string SubagentsRunning(int count) => $"{count} subagent{(count == 1 ? "" : "s")} running";

    public static string CommandsRunning(int count) => $"{count} command{(count == 1 ? "" : "s")} running";

    /// The short word every session surface shows. Detail lives on <see cref="Present"/>.
    public static string Label(AgentStatusDto dto) =>
        Present(dto.Status, dto.AwaitingInput, AgentAttention.WaitsOnUser(dto), dto.LiveSubagents,
            pending: false, UsageLimitSummary(dto.UsageLimit), launchStage: null, elapsed: null,
            terminalDialog: dto.TerminalDialog is not null, interruption: dto.Interruption, agentId: dto.Id).Label;

    public static string Label(AgentRow row) => ForRow(row, pending: false).Label;

    /// <paramref name="modelLabel"/> is the row's model as its machine's catalog labels it
    /// (<see cref="SessionModelCatalog.LabelFor(AgentRow)"/>); without one the curated list labels it.
    public static AgentStatusPresentation ForRow(
            AgentRow row, bool pending, bool answerExpected = false, RunningWork work = default, string? modelLabel = null,
            string? wakeUp = null) =>
        Present(
            row.Status, row.AwaitingInput, AgentAttention.WaitsOnUser(row), LiveSubagents(row.LiveSubagents, work), pending,
            UsageLimitSummary(row.UsageLimit),
            row.Origin == AgentOrigin.Pending ? LaunchStages.Label(row.LaunchStage) : null,
            elapsed: null,
            requester: row.RequesterDisplay, borrowedFrom: row.BorrowedFrom, answerExpected: answerExpected,
            model: modelLabel ?? SessionModelCatalog.Empty.LabelFor(row),
            harness: string.IsNullOrEmpty(row.Vendor) ? null : HostedHarnessCatalog.LabelFor(row.Vendor),
            ended: row.IsEndedSession,
            liveCommands: work.Commands,
            terminalDialog: row.TerminalDialog is not null, interruption: row.Interruption, agentId: row.Id,
            wakeUp: wakeUp);

    public const string ParkedNextStep = "The flow resumes it for the next round.";

    /// <paramref name="usageLimitSummary"/> is set only for a question the user must answer.
    public static AgentStatusPresentation Present(
            string status, bool? awaitingInput, bool waitsOnUser, int? liveSubagents, bool pending,
            string? usageLimitSummary, string? launchStage, string? elapsed,
            string? requester = null, string? borrowedFrom = null, bool answerExpected = false,
            string? model = null, string? harness = null, bool ended = false, int liveCommands = 0,
            bool terminalDialog = false, string? interruption = null, string? agentId = null,
            bool turnAttested = false, string? wakeUp = null) {
        var kind = AgentAttention.KindOf(
            status, awaitingInput, waitsOnUser, pending, answerExpected, usageLimitSummary is not null, terminalDialog);
        var label = kind switch {
            AgentStatusKind.Failed      => "Failed",
            AgentStatusKind.DaemonDown  => "Daemon not running",
            AgentStatusKind.Answer      => "Answer",
            AgentStatusKind.NeedsYou    => "Needs you",
            AgentStatusKind.Interrupted => "Interrupted",
            AgentStatusKind.Starting    => "Starting",
            AgentStatusKind.Resuming    => "Resuming",
            AgentStatusKind.Working     => "Working",
            AgentStatusKind.Idle        => "Idle",
            AgentStatusKind.Parked      => "Parked",
            AgentStatusKind.Done        => "Done",
            _                           => status,
        };
        if (string.IsNullOrEmpty(label)) return AgentStatusPresentation.None;

        // Elapsed and a "Starting …" stage already name the status, so they are the value
        // rather than a second line under the short word.
        var sentence =
            kind == AgentStatusKind.Working && !string.IsNullOrEmpty(elapsed) ? elapsed
            : kind == AgentStatusKind.Starting && launchStage is not null && launchStage.StartsWith("Starting", StringComparison.Ordinal) ? launchStage
            : kind == AgentStatusKind.DaemonDown ? "Its daemon is not running"
            : kind == AgentStatusKind.Answer ? "An answer is expected"
            : kind == AgentStatusKind.Resuming ? "Resuming after a daemon restart"
            : kind == AgentStatusKind.Interrupted ? "Not resumed after a daemon restart"
            : kind == AgentStatusKind.Parked ? "Parked between review rounds"
            : label;
        var facts = new List<AgentStatusFact> { new(sentence, null) };
        Add(facts, wakeUp);
        Add(facts, harness, "Harness");
        Add(facts, model, "Model");
        Add(facts, usageLimitSummary, "Usage limit");
        if (kind == AgentStatusKind.Parked) Add(facts, ParkedNextStep);
        if (kind == AgentStatusKind.Interrupted) {
            Add(facts, InterruptionReasons.Describe(interruption), "Reason");
            Add(facts, $"Retry with `kcap agent resume{(agentId is null ? "" : " " + agentId)}`, or stop it to discard it.");
        }
        if (terminalDialog) Add(facts, "Waiting for you in Terminal");
        if (pending && kind != AgentStatusKind.Answer) Add(facts, "Pending response");
        if (waitsOnUser && kind is not AgentStatusKind.Idle and not AgentStatusKind.Answer)
            Add(facts, "Waiting for input.");
        if (liveSubagents is { } live and > 0) Add(facts, SubagentsRunning(live));
        if (liveCommands > 0) Add(facts, CommandsRunning(liveCommands));
        if (kind == AgentStatusKind.Starting && sentence == "Starting") Add(facts, launchStage, "Launch");
        Add(facts, requester, "Requester");
        Add(facts, borrowedFrom, "Borrowed from");
        return new AgentStatusPresentation(kind, label, FormatTip(facts), facts) {
            Ended = ended, InForegroundTurn = kind == AgentStatusKind.Working && turnAttested,
        };
    }

    static void Add(List<AgentStatusFact> facts, string? text, string? caption = null) {
        if (!string.IsNullOrEmpty(text)) facts.Add(new(text, caption));
    }

    /// Blank line between facts, each caption above its value, as the status card draws them. The
    /// first line is the status sentence, which accessible names read.
    static string FormatTip(IReadOnlyList<AgentStatusFact> facts) {
        var lines = new List<string>();
        foreach (var fact in facts) {
            if (lines.Count > 0) lines.Add("");
            if (fact.HasCaption) lines.Add(fact.Caption!);
            lines.Add(fact.Text);
            if (fact.HasDetail) lines.Add(fact.Detail!);
        }
        return string.Join('\n', lines);
    }

    static string? UsageLimitSummary(UsageLimitNoticeDto? notice) =>
        UsageLimitNoticeDto.IsQuestion(notice) ? notice!.Summary : null;

    public static bool IsTerminal(string? status) => AgentRow.IsTerminalStatus(status);
}
