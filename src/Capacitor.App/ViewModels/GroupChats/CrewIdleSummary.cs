using ReactiveUI.Reactive;

namespace Capacitor.App.ViewModels.GroupChats;

/// The "N idle" chip the idle guests fold into when the bar has no room for each; its menu holds theirs. The bar keeps one
/// instance while the same guests are idle.
public sealed class CrewIdleSummary : ReactiveObject {
    public CrewIdleSummary(IReadOnlyList<CrewChip> guests) {
        Guests = guests;
        Refresh();
    }

    public IReadOnlyList<CrewChip> Guests { get; }

    public string Label => $"{Guests.Count} idle";

    public string AccessibleName => $"{Guests.Count} idle {(Guests.Count == 1 ? "guest" : "guests")}: {string.Join(", ", Guests.Select(g => g.Label))}";

    public IReadOnlyList<CrewMenuItem> Menu { get; private set => this.RaiseAndSetIfChanged(ref field, value); } = [];

    internal void Refresh() {
        IReadOnlyList<CrewMenuItem> menu = [.. Guests.SelectMany(g => g.Menu.Count == 0 ? [] : (IEnumerable<CrewMenuItem>)[CrewMenuItem.Caption(g.Label), .. g.Menu])];
        if (!CrewMenuItem.SameMenu(menu, Menu)) Menu = menu;
        this.RaisePropertyChanged(nameof(AccessibleName));
    }
}
