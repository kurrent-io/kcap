using Capacitor.Cli.Core.Plans;

namespace Capacitor.Client;

/// One task of a plan board. `TaskId` is the server's id, or `#` and its ordinal for a task sent without one;
/// `ServerId` is the server's alone. `Status` is the server's word, which `State` reads as pending when it does not know it.
public sealed record PlanBoardTask(string TaskId, string Title, string? Note, PlanTaskState State) {
    public string? ServerId { get; init; }
    public int Ordinal { get; init; }
    public string Status { get; init; } = "";

    public static PlanBoardTask From(PlanLedgerTaskDto task) => new(
        task.TaskId is { Length: > 0 } id ? id : $"#{task.Ordinal}",
        task.Title,
        string.IsNullOrWhiteSpace(task.Note) ? null : task.Note,
        StateOf(task.Status)) {
        ServerId = task.TaskId is { Length: > 0 } serverId ? serverId : null,
        Ordinal = task.Ordinal,
        Status = task.Status,
    };

    static PlanTaskState StateOf(string status) => status switch {
        "in_progress" => PlanTaskState.InProgress,
        "completed"   => PlanTaskState.Completed,
        "blocked"     => PlanTaskState.Blocked,
        "skipped"     => PlanTaskState.Skipped,
        _             => PlanTaskState.Pending,
    };
}
