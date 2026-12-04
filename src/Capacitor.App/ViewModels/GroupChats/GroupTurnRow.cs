using System.Reactive;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// One group turn's line above the composer, the action it allows and, for a guest's failed turn, the offer to hand it
/// to the host; a label is null when that action is not offered. Each button's name says whose turn it acts on, since
/// several lines can offer the same action.
public sealed class GroupTurnRow : ReactiveObject {
    public GroupTurnRow(string key, string text, string? actionLabel, bool isRunning, Func<Task> act,
            string? fallbackLabel = null, Func<Task>? fallback = null, string? actionName = null, string? fallbackName = null) {
        Key = key;
        Text = text;
        ActionLabel = actionLabel;
        ActionName = actionLabel is null ? null : actionName ?? actionLabel;
        IsRunning = isRunning;
        ActCommand = ReactiveCommand.CreateFromTask(act);
        FallbackLabel = fallback is null ? null : fallbackLabel;
        FallbackName = FallbackLabel is null ? null : fallbackName ?? FallbackLabel;
        FallbackCommand = fallback is null ? null : ReactiveCommand.CreateFromTask(fallback);
    }

    public string Key { get; }
    /// The agent the line is about.
    public string? ParticipantId { get; internal set; }
    public string Text { get; }
    public string? ActionLabel { get; }
    public string? ActionName { get; }
    public string? FallbackName { get; }
    public bool HasAction => ActionLabel is not null;
    /// The turn is running: the line carries the activity dot.
    public bool IsRunning { get; }
    public ReactiveCommand<Unit, Unit> ActCommand { get; }
    public string? FallbackLabel { get; }
    public bool HasFallback => FallbackLabel is not null;
    public ReactiveCommand<Unit, Unit>? FallbackCommand { get; }
}
