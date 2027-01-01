using System.Collections.ObjectModel;
using System.Reactive;
using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.Pages.WorkItemPage;

/// A section's list that shows its first few rows until it is expanded, so a long one leaves the sections under it in
/// view. It stays expanded as its rows are read again.
public sealed class WorkItemPageCappedList<T> : ReactiveObject {
    internal const int Cap = 3;

    ReadOnlyCollection<T> _items = ReadOnlyCollection<T>.Empty;
    bool _isExpanded;

    internal WorkItemPageCappedList() => ToggleCommand = ReactiveCommand.Create(Toggle);

    public int Count => _items.Count;
    public bool IsEmpty => _items.Count == 0;
    public bool Overflows => _items.Count > Cap;
    public bool IsExpanded => _isExpanded && Overflows;
    public IReadOnlyList<T> Visible => Overflows && !_isExpanded ? [.. _items.Take(Cap)] : _items;
    public string ToggleLabel => IsExpanded ? "Show fewer" : $"Show {_items.Count - Cap} more";
    public ReactiveCommand<Unit, Unit> ToggleCommand { get; }

    internal void Set(ReadOnlyCollection<T> items) {
        _items = items;
        RaiseChanged();
    }

    void Toggle() {
        if (!Overflows) return;
        _isExpanded = !_isExpanded;
        RaiseChanged();
    }

    void RaiseChanged() {
        this.RaisePropertyChanged(nameof(Count));
        this.RaisePropertyChanged(nameof(IsEmpty));
        this.RaisePropertyChanged(nameof(Overflows));
        this.RaisePropertyChanged(nameof(IsExpanded));
        this.RaisePropertyChanged(nameof(Visible));
        this.RaisePropertyChanged(nameof(ToggleLabel));
    }
}
