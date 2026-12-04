namespace Capacitor.App.ViewModels.GroupChats;

/// The "N idle" chip the idle guests fold into when the bar has no room for each; its menu holds theirs.
public sealed class CrewIdleSummary(IReadOnlyList<CrewChip> guests) {
    public IReadOnlyList<CrewChip> Guests { get; } = guests;

    public string Label => $"{Guests.Count} idle";

    public string AccessibleName => $"{Guests.Count} idle {(Guests.Count == 1 ? "guest" : "guests")}: {string.Join(", ", Guests.Select(g => g.Label))}";

    public IReadOnlyList<CrewMenuItem> Menu { get; } =
        [.. guests.SelectMany(g => g.Menu.Count == 0 ? [] : (IEnumerable<CrewMenuItem>)[CrewMenuItem.Caption(g.Label), .. g.Menu])];
}
