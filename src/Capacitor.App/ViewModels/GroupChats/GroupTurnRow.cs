using System.Reactive;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// One group turn's line above the composer and the single action it allows; ActionLabel is null when there is none.
public sealed class GroupTurnRow : ReactiveObject {
    public GroupTurnRow(string key, string text, string? actionLabel, bool isRunning, Func<Task> act) {
        Key = key;
        Text = text;
        ActionLabel = actionLabel;
        IsRunning = isRunning;
        ActCommand = ReactiveCommand.CreateFromTask(act);
    }

    public string Key { get; }
    public string Text { get; }
    public string? ActionLabel { get; }
    public bool HasAction => ActionLabel is not null;
    /// The turn is running: the line carries the activity dot.
    public bool IsRunning { get; }
    public ReactiveCommand<Unit, Unit> ActCommand { get; }
}
