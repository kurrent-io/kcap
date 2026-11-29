using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;

namespace Capacitor.App.Views;

/// Extends a session view's chat host beneath its header in Modern mode so the transcript scrolls
/// under the live backdrop-blur bar while starting cleanly below it at rest.
internal static class ModernHeaderOverlap {
    public static void Attach(Control view, Control headerOverlay, Control? banner, ChatTabView chatHost) {
        TopLevel? root = null;

        void Apply() {
            var modern = root?.Classes.Contains(DesktopModernChrome.ModernClass) == true;
            var overlap = modern && headerOverlay.IsVisible && banner?.IsVisible != true
                ? Math.Max(0, headerOverlay.Bounds.Height)
                : 0;
            chatHost.Margin = overlap > 0 ? new Thickness(0, -overlap, 0, 0) : default;
            chatHost.HeaderOverlap = overlap;
        }

        void OnClassesChanged(object? sender, NotifyCollectionChangedEventArgs e) => Apply();

        headerOverlay.SizeChanged += (_, _) => Apply();
        headerOverlay.PropertyChanged += (_, e) => {
            if (e.Property == Visual.IsVisibleProperty) Apply();
        };
        if (banner is not null) {
            banner.PropertyChanged += (_, e) => {
                if (e.Property == Visual.IsVisibleProperty) Apply();
            };
        }
        view.AttachedToVisualTree += (_, _) => {
            root = TopLevel.GetTopLevel(view);
            if (root is not null) root.Classes.CollectionChanged += OnClassesChanged;
            Apply();
        };
        view.DetachedFromVisualTree += (_, _) => {
            if (root is not null) root.Classes.CollectionChanged -= OnClassesChanged;
            root = null;
            Apply();
        };
        Apply();
    }
}
