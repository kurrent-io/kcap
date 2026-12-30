using System.Collections.ObjectModel;
using Lucide.Avalonia;

namespace Capacitor.App.ViewModels;

/// One entry of a row's right-click menu, bound to the rows it acts on. <see cref="IconBrushKey"/> names an app
/// brush resource for the icon; null keeps the text colour. <see cref="StartsGroup"/> draws a divider above it.
public sealed record RowMenuItem(LucideIconKind Icon, string Label, Action Run,
    bool StartsGroup = false,
    string? IconBrushKey = null) {
    /// The groups in order, a divider between each two that have items.
    public static ReadOnlyCollection<RowMenuItem> Grouped(params IEnumerable<IReadOnlyList<RowMenuItem>> groups) =>
        new([.. groups.Where(group => group.Count > 0).SelectMany((group, g) => group.Select((item, i) => item with { StartsGroup = g > 0 && i == 0 }))]);
}
