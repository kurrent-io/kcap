using Avalonia.Controls;

namespace Capacitor.App.Views;

/// Marks a capped composer region that holds more than it shows, so it becomes a tab stop that
/// Page Up and Page Down can scroll.
internal static class ComposerOverflow {
    public static void Update(object? sender, ScrollChangedEventArgs e) {
        if (e.Source == sender && sender is ScrollViewer scroll)
            scroll.Classes.Set("hasOverflow", scroll.Extent.Height > scroll.Viewport.Height + 1);
    }
}
