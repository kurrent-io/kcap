using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Capacitor.Cli.Core.Plans;

namespace Capacitor.Cli.Harness.Claude;

/// <summary>A Claude PostToolUse that moves the agent's record of plan progress — a subagent dispatched for
/// a task, or a workflow ledger file such as the Superpowers <c>progress.md</c> — or writes kcap plan
/// tasks. Before the session has plan tasks a ledger write is the moment it is reminded to declare them;
/// after, a ledger line or dispatch the plan does not reflect yet is the moment it is reminded to update
/// one.</summary>
sealed partial record ClaudeTaskListEvent(string SessionId, ClaudeTaskListEvent.Moment Kind, bool FromLedger = false) {
    public enum Moment { Created, Completed, PlanWritten }

    /// <summary>A task the agent's own record moved: <see cref="Task"/> is its label there ("N" for
    /// "Task N"), <see cref="Status"/> the kcap status it implies.</summary>
    public sealed record TaskMove(string Task, string Status);

    /// <summary>Superpowers' executing-plans and subagent-driven-development keep their ledger under this
    /// name, usually appended from the same shell call as the commit.</summary>
    internal const string LedgerFileName = "progress.md";

    public IReadOnlyList<TaskMove> Moves { get; init; } = [];

    /// <summary>The tasks a plan write's result reported, and whether they are the plan's whole list
    /// (<c>set_plan_tasks</c>) or one changed task (<c>update_plan_task</c>).</summary>
    public IReadOnlyList<PlanTaskState> PlanTasks { get; init; } = [];
    public bool PlanTasksAreWhole { get; init; }

    /// <summary>Null for anything else, for a call that failed, and for a subagent's call: the
    /// coordinating session owns the plan, so a subagent's task list is not one to mirror. The session
    /// id comes back dashless, the form the disabled-session markers are keyed by.</summary>
    public static ClaudeTaskListEvent? Parse(string body) {
        JsonObject? hook;
        try { hook = JsonNode.Parse(body) as JsonObject; } catch { return null; }
        if (hook is null || Text(hook["hook_event_name"]) != "PostToolUse") return null;
        if (!string.IsNullOrEmpty(Text(hook["agent_id"])) || IsError(hook["tool_response"])) return null;

        var sessionId = Text(hook["session_id"])?.Replace("-", "");
        if (string.IsNullOrWhiteSpace(sessionId)) return null;

        var tool  = Text(hook["tool_name"]);
        var input = hook["tool_input"] as JsonObject;

        if (LedgerWrite(tool, input) is { } written) {
            var moves = LedgerMoves(written);
            var kind  = moves.Any(m => m.Status == PlanTaskState.Completed) ? Moment.Completed : Moment.Created;
            return new(sessionId, kind, FromLedger: true) { Moves = moves };
        }

        if (tool == "Agent")
            return Text(input?["description"]) is { } description && DispatchedTask().Match(description) is { Success: true } m
                ? new(sessionId, Moment.Created) { Moves = [new(m.Groups[1].Value, PlanTaskState.InProgress)] }
                : null;

        if (!WritesTasks(tool)) return null;

        var (tasks, whole) = PlanTaskState.FromResult(hook["tool_response"]);
        return new(sessionId, Moment.PlanWritten) { PlanTasks = tasks, PlanTasksAreWhole = whole };
    }

    /// <summary>The reminder for a session with no plan tasks. Null for anything but a ledger write (a
    /// dispatch says nothing about a plan the session never declared), and when the session id cannot be
    /// rendered safely inside a code span.</summary>
    public string? Nudge() {
        if (!FromLedger || !Guid.TryParseExact(SessionId, "N", out _)) return null;

        var opening = Kind == Moment.Completed
            ? "You recorded a finished task in your ledger, but this session has recorded no kcap plan, so its progress is invisible in kcap. "
            : "You are keeping a plan ledger; kcap does not see it. ";

        return opening +
            "Mirror it through the kcap-plans MCP tools: `declare_plan_document` (kind `plan`) for the plan file your ledger's first line names, then `set_plan_tasks` with its whole ordered task list and current statuses, " +
            "then `update_plan_task` in the same turn as every status change you make to your own ledger. " +
            "If this session already continues a kcap plan, use `update_plan_task` on it rather than declaring another. " +
            $"Pass `session_id` (`{SessionId}`) if a tool cannot resolve the session.";
    }

    /// <summary>The moves the plan does not reflect yet, each with the plan task it names. A move whose
    /// task the session never saw in a plan result is skipped: the hook cannot tell whether it lags.</summary>
    public IReadOnlyList<(TaskMove Move, PlanTaskState Task)> Lagging(IReadOnlyList<PlanTaskState> plan) {
        var lagging = new List<(TaskMove, PlanTaskState)>();
        foreach (var move in Moves) {
            if (PlanTaskState.Find(plan, move.Task) is { } task && task.Lags(move.Status))
                lagging.Add((move, task));
        }
        return lagging;
    }

    public static string? PairingNudge(IReadOnlyList<(TaskMove Move, PlanTaskState Task)> lagging) {
        var calls = lagging
            .Where(l => PlanTaskState.IsSafeId(l.Task.TaskId))
            .Select(l => $"Task {l.Move.Task} is `{l.Task.Status}` there: call `update_plan_task` with `task_id` `{l.Task.TaskId}` and `status` `{l.Move.Status}`.")
            .ToList();
        if (calls.Count == 0) return null;

        return "Your own record moved a plan task that kcap's plan has not caught up with. " +
            string.Join(" ", calls) +
            " Pair every dispatch and ledger line with its `update_plan_task` in the same turn: `in_progress` when you start or dispatch a task, `completed` when it passes review.";
    }

    public static string RenderHookOutput(string nudge) =>
        new JsonObject {
            ["hookSpecificOutput"] = new JsonObject {
                ["hookEventName"]     = "PostToolUse",
                ["additionalContext"] = nudge
            }
        }.ToJsonString();

    /// <summary>The text a call wrote into a ledger file, or null when it wrote none. A shell command
    /// counts when it redirects, tees, or writes through a content cmdlet into the file; the path
    /// before the name usually sits behind a variable, so only the name is matched.</summary>
    static string? LedgerWrite(string? tool, JsonObject? input) {
        switch (tool) {
            case "Bash":
                return Text(input?["command"]) is { } bash && BashLedgerWrite().IsMatch(bash) ? bash : null;
            // PowerShell's own spelling, kept apart so the shared Bash rule is untouched on every OS.
            case "PowerShell":
                return Text(input?["command"]) is { } powershell ? PowerShellWritten(powershell) : null;
            case "Write" or "Edit":
                if (Text(input?["file_path"]) is not { } path || !string.Equals(Path.GetFileName(path), LedgerFileName, StringComparison.OrdinalIgnoreCase)) return null;
                return Text(input?["content"]) ?? Text(input?["new_string"]) ?? "";
            default:
                return null;
        }
    }

    /// <summary>The ledger's own entry form, "Task N: dispatched …" or "Task N: complete …"; a bare
    /// "complete" elsewhere in a command, such as a commit message, says nothing about a task.</summary>
    static List<TaskMove> LedgerMoves(string written) =>
        LedgerEntry().Matches(written)
            .Select(m => new TaskMove(m.Groups[1].Value,
                m.Groups[2].Value.StartsWith("complete", StringComparison.OrdinalIgnoreCase) || m.Groups[2].Value.Equals("done", StringComparison.OrdinalIgnoreCase)
                    ? PlanTaskState.Completed
                    : PlanTaskState.InProgress))
            .ToList();

    /// <summary>A declared document alone is not a ledger the user can watch: a session that declares
    /// its spec and then tracks the plan only in its own file still needs the reminder.</summary>
    static bool WritesTasks(string? tool) =>
        PlanToolNames.IsWrite(tool) && !tool!.EndsWith(PlanToolNames.DeclareDocument, StringComparison.Ordinal);

    [GeneratedRegex(@"\bTask\s+([\w.-]+)\s*:\s*(dispatched|started|in[ _-]?progress|completed?|done)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LedgerEntry();

    /// <summary>Subagent-driven development describes each implementer dispatch as "Implement Task N: …".</summary>
    [GeneratedRegex(@"^Implement\s+Task\s+([\w.-]+?)\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex DispatchedTask();

    /// <summary>Bash's redirects and tee, byte for byte as before PowerShell was read as a shell: a
    /// Bash call matches exactly what it always matched, on every platform.</summary>
    [GeneratedRegex("""(?:>>?|\btee\b(?:\s+-a)?)\s*["']?[^\s;&|<>"']*progress\.md\b""", RegexOptions.IgnoreCase)]
    private static partial Regex BashLedgerWrite();

    /// <summary>PowerShell's own append spelling is a cmdlet that names its destination either positionally
    /// or behind a path parameter, anywhere among its other parameters; the redirects alone do not cover
    /// a call from Claude's Windows shell. A parameter's value is skipped so a path it merely reads is
    /// not the destination, but a path parameter's value <em>is</em> the destination and what follows it
    /// is content, so a path parameter is never skipped: in <c>-Path notes.md 'progress.md'</c> the
    /// ledger's name is the line being appended, not the file. A quoted destination may hold spaces, so
    /// it is matched whole, and the name must start at a path boundary, or a sibling such as
    /// <c>notprogress.md</c> reads as the ledger.</summary>
    [GeneratedRegex("""(?:>>?|\btee\b(?:\s+-a)?|\b(?:add-content|set-content|out-file|tee-object)\b(?:\s+|[^;&|]*?\s-{1,2}(?:path|filepath|literalpath|append)\b|(?:(?!-{1,2}(?:path|filepath|literalpath)\b)[^;&|])*?\s-{1,2}(?!(?:path|filepath|literalpath)\b)\w+\s+(?:"[^"]*"|'[^']*'|[^\s;&|()}"']+)(?=[\s;&|]|$)))\s*(?:"[^"]*[/\\]|'[^']*[/\\]|[^\s;&|<>"']*[/\\]|["'])?progress\.md(?![.\w])""", RegexOptions.IgnoreCase)]
    private static partial Regex PowerShellLedgerWrite();

    /// <summary>`-WhatIf` reports the operation it would perform and writes nothing, so the ledger never
    /// sees the line; `-WhatIf:$false` performs it. Only the full switch name is read, because a prefix
    /// rule would read `Out-File -Width` as suppression and lose a real write.</summary>
    [GeneratedRegex(@"-{1,2}whatif\b(?!\s*:\s*\$false\b)", RegexOptions.IgnoreCase)]
    private static partial Regex PowerShellWhatIf();

    /// <summary>The text the command writes into the ledger, or null when it writes none: a content cmdlet
    /// naming it as its destination, or a redirect into it. A statement carrying an effective `-WhatIf`
    /// writes nothing, so its entries are left out — a completion the parse would otherwise report from a
    /// line that never landed. A statement that does write is kept whole, pipeline input included, because
    /// a piped write's entry sits in the segment before the cmdlet.</summary>
    static string? PowerShellWritten(string command) {
        var masked  = MaskQuoted(command);
        var written = new List<string>();
        var start   = 0;
        for (var i = 0; i <= masked.Length; i++) {
            if (i < masked.Length && masked[i] is not ('\n' or ';')) continue;
            if (i < masked.Length && masked[i] == '\n' && Continues(masked, i)) continue;
            if (WritesLedger(command[start..i], masked[start..i])) written.Add(command[start..i]);
            start = i + 1;
        }
        return written.Count == 0 ? null : string.Join("\n", written);
    }

    /// <summary>Whether a statement writes the ledger: one of its pipeline segments names it as the
    /// destination and carries no effective `-WhatIf`, which binds to the cmdlet it is written on alone.</summary>
    static bool WritesLedger(string statement, string maskedStatement) {
        var start = 0;
        for (var i = 0; i <= maskedStatement.Length; i++) {
            if (i < maskedStatement.Length && maskedStatement[i] is not ('|' or '&')) continue;
            if (PowerShellLedgerWrite().IsMatch(statement[start..i]) && !PowerShellWhatIf().IsMatch(maskedStatement[start..i])) return true;
            start = i + 1;
        }
        return false;
    }

    /// <summary>A backtick at the end of a line continues the command on the next one, so that newline is
    /// no statement boundary. Quotes are masked first: a `;` written into the ledger ends nothing, and a
    /// quoted `-WhatIf` is content.</summary>
    static bool Continues(string masked, int newline) {
        var i = newline - 1;
        if (i >= 0 && masked[i] == '\r') i--;
        return i >= 0 && masked[i] == '`';
    }

    /// <summary>The command's own text, with every quoted span replaced by as many neutral characters:
    /// the quotes keep their places in the line but contribute no switch and no separator. Inside a
    /// double-quoted string a backtick makes the next character content, so an escaped quote does not end
    /// it; inside a single-quoted one a backtick is literal and a doubled quote is the escape.</summary>
    static string MaskQuoted(string text) {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++) {
            if (chars[i] is not ('\'' or '"')) continue;
            var quote = chars[i];
            chars[i] = 'x';
            for (i++; i < chars.Length; i++) {
                if (quote == '"' && chars[i] == '`') {
                    chars[i] = 'x';
                    if (i + 1 < chars.Length) chars[++i] = 'x';
                    continue;
                }
                if (chars[i] == quote) {
                    chars[i] = 'x';
                    if (quote == '\'' && i + 1 < chars.Length && chars[i + 1] == '\'') chars[++i] = 'x';
                    else break;
                    continue;
                }
                chars[i] = 'x';
            }
        }
        return new string(chars);
    }

    static bool IsError(JsonNode? response) =>
        response is JsonObject o && (o["isError"] ?? o["is_error"]) is JsonValue v && v.TryGetValue<bool>(out var error) && error;

    static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
