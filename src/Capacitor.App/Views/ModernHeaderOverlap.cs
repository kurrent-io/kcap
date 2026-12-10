using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;

namespace Capacitor.App.Views;

/// A surface that scrolls beneath a session header: it is pulled up under the header and told how
/// much of its top the header covers, so its content can start below the header at rest.
internal interface IHeaderOverlapHost {
    Thickness Margin { get; set; }
    double HeaderOverlap { get; set; }
}

/// Extends a session view's scrolling surfaces beneath its header in Modern mode so they scroll
/// under the live backdrop-blur bar while starting cleanly below it at rest.
internal static class ModernHeaderOverlap {
    public static void Attach(Control view, Control headerOverlay, Control? banner, params IHeaderOverlapHost[] hosts) {
        TopLevel? root = null;

        void Apply() {
            var glass = root?.Classes.Contains(DesktopModernChrome.GlassClass) == true;
            var overlap = glass && headerOverlay.IsVisible && banner?.IsVisible != true
                ? Math.Max(0, headerOverlay.Bounds.Height)
                : 0;
            foreach (var host in hosts) {
                host.Margin = overlap > 0 ? new Thickness(0, -overlap, 0, 0) : default;
                host.HeaderOverlap = overlap;
            }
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
