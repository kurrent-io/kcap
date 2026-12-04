using System.Globalization;
using System.Reactive;
using Avalonia.Collections;
using Capacitor.Cli.Core.Harness.Claude;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels;

/// The agent's task list as the composer band shows it: folded to the current task until opened, and gone
/// once nothing is left to do.
public sealed class AgentTaskCardViewModel : ReactiveObject, IDisposable {
    readonly AvaloniaList<PlanTaskRow> _rows = new();
    IReadOnlyList<ClaudeDesktopTask> _tasks = [];

    public AgentTaskCardViewModel() => ToggleCommand = ReactiveCommand.Create(() => { IsExpanded = !IsExpanded; });

    public IAvaloniaReadOnlyList<PlanTaskRow> Rows => _rows;
    public bool HasRows => _rows.Count > 0;
    public ReactiveCommand<Unit, Unit> ToggleCommand { get; }
    public string HeaderText { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = "";

    /// The task in progress, or else the next one to start.
    public PlanTaskRow? Current { get; private set => this.RaiseAndSetIfChanged(ref field, value); }

    public string AccessibleName {
        get {
            if (Current is not { } current) return "Tasks, none open";
            return string.Create(CultureInfo.InvariantCulture,
                $"Tasks, {Done} of {_tasks.Count} done, current: {current.Title}, {(IsExpanded ? "expanded" : "collapsed")}");
        }
    }

    public bool IsExpanded {
        get;
        private set {
            if (field == value) return;
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(AccessibleName));
        }
    }

    public bool SessionOver {
        get;
        set {
            if (field == value) return;
            field = value;
            foreach (var row in _rows) row.Present(value);
        }
    }

    int Done => _tasks.Count(t => t.State == ClaudeDesktopTaskState.Completed);

    internal void Show(IReadOnlyList<ClaudeDesktopTask> tasks) {
        _tasks = tasks;
        var open = Done < tasks.Count;
        // A row is a position: the tool's updates name tasks by it, and keeping the row keeps its pulse running.
        var wanted = open ? tasks.Select((_, i) => Row((i + 1).ToString(CultureInfo.InvariantCulture))).ToList() : [];
        StableRows.Sync(_rows, wanted);
        for (var i = 0; i < _rows.Count; i++)
            _rows[i].Present(new PlanBoardTask(_rows[i].TaskId, tasks[i].Title, null, State(tasks[i].State)), SessionOver);

        Current = _rows.FirstOrDefault(r => r.IsInProgress) ?? _rows.FirstOrDefault(r => !r.IsCompleted);
        HeaderText = Current is { } current
            ? string.Create(CultureInfo.InvariantCulture, $"Tasks {Done}/{tasks.Count} · {current.Title}")
            : "";
        if (!open) IsExpanded = false;
        this.RaisePropertyChanged(nameof(HasRows));
        this.RaisePropertyChanged(nameof(AccessibleName));
    }

    PlanTaskRow Row(string position) => _rows.FirstOrDefault(r => r.TaskId == position) ?? new PlanTaskRow(position);

    static PlanTaskState State(ClaudeDesktopTaskState state) => state switch {
        ClaudeDesktopTaskState.InProgress => PlanTaskState.InProgress,
        ClaudeDesktopTaskState.Completed  => PlanTaskState.Completed,
        _                                 => PlanTaskState.Pending,
    };

    public void Dispose() => ToggleCommand.Dispose();
}
