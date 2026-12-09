using Capacitor.App.Services;
using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.App.ViewModels;

/// The one session status every surface reads: a single kind, word, and tip.
public static class SessionStatusDots {
    /// The daemon's finished-turn verdict, for an agent the user can answer: a flow participant
    /// between rounds waits on the flow, so nothing here may describe it as waiting on the user.
    public static bool WaitsOnUser(AgentStatusDto dto) =>
        dto.AwaitingInput == true && AgentActionService.AcceptsTypedInput(dto.Kind);

    /// Failed, waiting on the user, a usage-limit question, or a terminal dialog. A pending
    /// permission is the other source.
    public static bool NeedsAttention(AgentStatusDto dto) =>
        dto.Status is "Failed" or "Interrupted" || WaitsOnUser(dto) || UsageLimitNoticeDto.IsQuestion(dto.UsageLimit)
     || dto.TerminalDialog is not null;

    /// The merged-row twins of the two rules above, for rail rows from either lane.
    public static bool WaitsOnUser(AgentRow row) =>
        row.AwaitingInput == true && AgentActionService.AcceptsTypedInput(row.Kind);

    public static bool NeedsAttention(AgentRow row) =>
        row.Status is "Failed" or "Interrupted" || WaitsOnUser(row) || UsageLimitNoticeDto.IsQuestion(row.UsageLimit)
     || row.TerminalDialog is not null;

    /// The daemon forgets a subagent at every pause, and a transcript hears of one a read later,
    /// or never where its feed cannot be read, so a session runs what either source still sees.
    public static int LiveSubagents(int? daemon, RunningWork work) => Math.Max(daemon ?? 0, work.Subagents);

    /// Running and mid-turn. Background subagents and commands leave a waiting agent idle: it takes a
    /// message, and work that hangs for days cannot pass for a busy agent.
    public static bool IsWorking(string status, bool? awaitingInput) =>
        status == "Running" && awaitingInput == false;

    public static string SubagentsRunning(int count) => $"{count} subagent{(count == 1 ? "" : "s")} running";

    public static string CommandsRunning(int count) => $"{count} command{(count == 1 ? "" : "s")} running";

    /// The short word every session surface shows. Detail lives on <see cref="Present"/>.
    public static string Label(AgentStatusDto dto) =>
        Present(dto.Status, dto.AwaitingInput, WaitsOnUser(dto), dto.LiveSubagents,
            pending: false, UsageLimitSummary(dto.UsageLimit), launchStage: null, elapsed: null,
            terminalDialog: dto.TerminalDialog is not null, interruption: dto.Interruption, agentId: dto.Id).Label;

    public static string Label(AgentRow row) => ForRow(row, pending: false).Label;

    /// <paramref name="modelLabel"/> is the row's model as its machine's catalog labels it
    /// (<see cref="SessionModelCatalog.LabelFor(AgentRow)"/>); without one the curated list labels it.
    public static AgentStatusPresentation ForRow(
            AgentRow row, bool pending, bool answerExpected = false, RunningWork work = default, string? modelLabel = null,
            string? wakeUp = null) =>
        Present(
            row.Status, row.AwaitingInput, WaitsOnUser(row), LiveSubagents(row.LiveSubagents, work), pending,
            UsageLimitSummary(row.UsageLimit),
            row.Origin == AgentOrigin.Pending ? LaunchStages.Label(row.LaunchStage) : null,
            elapsed: null,
            requester: row.RequesterDisplay, borrowedFrom: row.BorrowedFrom, answerExpected: answerExpected,
            model: modelLabel ?? SessionModelCatalog.Empty.LabelFor(row),
            harness: string.IsNullOrEmpty(row.Vendor) ? null : HostedHarnessCatalog.LabelFor(row.Vendor),
            ended: row.IsEndedSession,
            liveCommands: work.Commands,
            terminalDialog: row.TerminalDialog is not null, interruption: row.Interruption, agentId: row.Id,
            wakeUp: wakeUp, stale: row.IsStale);

    /// The server flags only how long the session has been quiet, so the tip claims nothing about
    /// whether the agent is still running: an agent killed without a session end stays stale.
    public const string StaleNextStep = "No end has been recorded, so the agent may still be running. You can still open the session.";

    public const string ParkedNextStep = "The flow resumes it for the next round.";

    /// First match wins, so two surfaces cannot draw different marks for the same facts.
    /// <paramref name="usageLimitSummary"/> is set only for a question the user must answer.
    /// <paramref name="stale"/> is the server's idle flag, which outranks only the bare "Running" that
    /// claims nothing about the turn: anything the daemon actually reported is still shown.
    public static AgentStatusPresentation Present(
            string status, bool? awaitingInput, bool waitsOnUser, int? liveSubagents, bool pending,
            string? usageLimitSummary, string? launchStage, string? elapsed,
            string? requester = null, string? borrowedFrom = null, bool answerExpected = false,
            string? model = null, string? harness = null, bool ended = false, int liveCommands = 0,
            bool terminalDialog = false, string? interruption = null, string? agentId = null,
            bool turnAttested = false, string? wakeUp = null, bool stale = false) {
        var kind =
            status == "Failed" ? AgentStatusKind.Failed
            // Nothing else the row says can be acted on while no daemon runs it.
            : status == AgentRow.DaemonDownStatus ? AgentStatusKind.DaemonDown
            : answerExpected ? AgentStatusKind.Answer
            : pending || usageLimitSummary is not null || terminalDialog ? AgentStatusKind.NeedsYou
            : status == "Interrupted" ? AgentStatusKind.Interrupted
            : status == "Starting" ? AgentStatusKind.Starting
            : status == "Resuming" ? AgentStatusKind.Resuming
            : IsWorking(status, awaitingInput) ? AgentStatusKind.Working
            : waitsOnUser || status == "Idle" ? AgentStatusKind.Idle
            : status == AgentRow.ParkedStatus ? AgentStatusKind.Parked
            : stale && status == "Running" ? AgentStatusKind.Stale
            : status == "Completed" ? AgentStatusKind.Done
            : AgentStatusKind.Other;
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
            AgentStatusKind.Stale       => "Stale",
            AgentStatusKind.Done        => "Done",
            _                           => status,
        };
        if (string.IsNullOrEmpty(label)) return AgentStatusPresentation.None;

        // Elapsed and a "Starting …" stage already name the status, so they are the value
        // rather than a second line under the short word.
        var sentence =
            kind == AgentStatusKind.Working && !string.IsNullOrEmpty(elapsed) ? elapsed
            : kind == AgentStatusKind.Starting && launchStage is { } stage && stage.StartsWith("Starting", StringComparison.Ordinal) ? stage
            : kind == AgentStatusKind.DaemonDown ? "Its daemon is not running"
            : kind == AgentStatusKind.Answer ? "An answer is expected"
            : kind == AgentStatusKind.Resuming ? "Resuming after a daemon restart"
            : kind == AgentStatusKind.Interrupted ? "Not resumed after a daemon restart"
            : kind == AgentStatusKind.Stale ? "No activity for over an hour"
            : kind == AgentStatusKind.Parked ? "Parked between review rounds"
            : label;
        var facts = new List<AgentStatusFact> { new(sentence, null) };
        Add(facts, wakeUp);
        Add(facts, harness, "Harness");
        Add(facts, model, "Model");
        Add(facts, usageLimitSummary, "Usage limit");
        if (kind == AgentStatusKind.Stale) Add(facts, StaleNextStep);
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
        return new AgentStatusPresentation(kind, label, FormatTip(facts),
            kind is AgentStatusKind.Working or AgentStatusKind.Starting or AgentStatusKind.Resuming, facts) {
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

    /// Dominant surfaced status for a collapsed session group. Null when every child is settled or
    /// only carrying the daemon's own word. The accessible name counts the dominant kind; the tip
    /// lists only the sessions that surfaced, one line each, so a busy group's hover stays short.
    public static AgentStatusPresentation? Rollup(
            IEnumerable<AgentRow> rows, IReadOnlySet<string> pending, IReadOnlySet<string>? answering = null,
            IReadOnlyDictionary<string, RunningWork>? work = null, IReadOnlyDictionary<string, string>? wakeUps = null) {
        var presented = rows
            .Select(row => (Row: row, Status: ForRow(row, pending.Contains(row.Id), answering?.Contains(row.Id) ?? false,
                work?.GetValueOrDefault(row.Key) ?? default)))
            .Where(item => item.Status.HasLabel)
            .OrderBy(item => (int)item.Status.Kind)
            .ThenBy(item => item.Row.Id, StringComparer.Ordinal)
            .ToList();
        var surfaced = presented.Where(item => item.Status.Kind is not AgentStatusKind.Stale and not AgentStatusKind.Done and not AgentStatusKind.Other).ToList();
        if (surfaced.Count == 0) return null;
        var dominant = surfaced[0].Status.Kind;
        var count = surfaced.Count(item => item.Status.Kind == dominant);
        var name = RollupName(dominant, count);
        var facts = new List<AgentStatusFact> { new(name, null) };
        foreach (var item in surfaced.Take(RollupTipSessions)) {
            var who = string.IsNullOrEmpty(item.Row.Title) ? item.Row.Id : item.Row.Title;
            var sentence = item.Status.Facts.Count > 0 ? item.Status.Facts[0].Text : item.Status.Label;
            var wakeUp = wakeUps?.GetValueOrDefault(item.Row.Key) is { } fact ? $" · {fact}" : "";
            facts.Add(new($"{who} — {sentence}{wakeUp}", null));
        }
        if (surfaced.Count > RollupTipSessions) facts.Add(new($"and {surfaced.Count - RollupTipSessions} more", null));
        return surfaced[0].Status with { Tip = string.Join('\n', facts.Select(fact => fact.Text)), Facts = facts };
    }

    const int RollupTipSessions = 4;

    static string RollupName(AgentStatusKind kind, int count) {
        var sessions = count == 1 ? "session" : "sessions";
        var state = kind switch {
            AgentStatusKind.Failed      => "failed",
            AgentStatusKind.DaemonDown  => count == 1 ? "has no daemon running" : "have no daemon running",
            AgentStatusKind.Answer      => count == 1 ? "needs an answer" : "need an answer",
            AgentStatusKind.NeedsYou    => count == 1 ? "needs you" : "need you",
            AgentStatusKind.Interrupted => "interrupted",
            AgentStatusKind.Starting    => "starting",
            AgentStatusKind.Resuming    => "resuming",
            AgentStatusKind.Working     => "working",
            AgentStatusKind.Idle        => "idle",
            _                           => "active",
        };
        return $"{count} {sessions} {state}";
    }

    static string? UsageLimitSummary(UsageLimitNoticeDto? notice) =>
        UsageLimitNoticeDto.IsQuestion(notice) ? notice!.Summary : null;

    public static bool IsTerminal(string? status) => AgentRow.IsTerminalStatus(status);
}
