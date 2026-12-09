using System.Text.Json;

namespace Capacitor.Cli.Core.Harness.Claude;

/// <summary>The task list the Claude Desktop app shows, folded from the calls to its own two tools.</summary>
public static class ClaudeDesktopTaskList {
    const string UpdateTool = "mcp__ccd_turn__update_plan";
    const string WrapUpTool = "mcp__ccd_turn__wrap_up";

    public static bool IsListTool(string? toolName) => toolName is UpdateTool or WrapUpTool;

    /// <summary>The list after one call, or <paramref name="tasks"/> itself when the call changes nothing.</summary>
    public static IReadOnlyList<ClaudeDesktopTask> Apply(IReadOnlyList<ClaudeDesktopTask> tasks, string toolName, string? inputJson) {
        if (!IsListTool(toolName) || string.IsNullOrWhiteSpace(inputJson)) return tasks;

        try {
            using var doc = JsonDocument.Parse(inputJson);
            var input = doc.RootElement;
            // A wrap-up that waits on the user ticks nothing off: the app keeps the list and a later update advances it.
            if (toolName == WrapUpTool)
                return input.Bool("blocked") == true ? tasks : Changed(tasks, [.. tasks.Select(t => t with { State = ClaudeDesktopTaskState.Completed })]);

            if (input.Arr("items") is { } items) return Changed(tasks, Read(items));

            var next = tasks.ToArray();
            if (input.Bool("advance") == true) Advance(next);
            if (input.Arr("done") is { } done)
                foreach (var position in done.EnumerateArray())
                    if (position.IsNumber && position.TryGetInt32(out var p)) Set(next, p, ClaudeDesktopTaskState.Completed);
            if (input.Num("start") is { } start and > 0 and <= int.MaxValue) Set(next, (int) start, ClaudeDesktopTaskState.InProgress);
            return Changed(tasks, next);
        } catch (JsonException) {
            return tasks;
        }
    }

    static IReadOnlyList<ClaudeDesktopTask> Changed(IReadOnlyList<ClaudeDesktopTask> before, ClaudeDesktopTask[] after) =>
        before.SequenceEqual(after) ? before : after;

    static ClaudeDesktopTask[] Read(JsonElement items) => [
        .. items.EnumerateArray()
            .Where(item => item.Str("content") is { Length: > 0 })
            .Select(item => new ClaudeDesktopTask(item.Str("content")!, item.Str("status") switch {
                "in_progress" => ClaudeDesktopTaskState.InProgress,
                "completed"   => ClaudeDesktopTaskState.Completed,
                _             => ClaudeDesktopTaskState.Pending,
            }))
    ];

    static void Advance(ClaudeDesktopTask[] tasks) {
        for (var i = 0; i < tasks.Length; i++)
            if (tasks[i].State == ClaudeDesktopTaskState.InProgress) Set(tasks, i + 1, ClaudeDesktopTaskState.Completed);
        var next = Array.FindIndex(tasks, t => t.State == ClaudeDesktopTaskState.Pending);
        if (next >= 0) Set(tasks, next + 1, ClaudeDesktopTaskState.InProgress);
    }

    /// <summary><paramref name="position"/> counts from one, as the tool does.</summary>
    static void Set(ClaudeDesktopTask[] tasks, int position, ClaudeDesktopTaskState state) {
        if (position >= 1 && position <= tasks.Length) tasks[position - 1] = tasks[position - 1] with { State = state };
    }
}
