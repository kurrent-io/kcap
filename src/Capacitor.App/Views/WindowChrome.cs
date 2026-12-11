using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Capacitor.App.Platform.Mac;

namespace Capacitor.App.Views;

/// Handles presses on blank custom title-bar space. Buttons consume their own presses.
public static class WindowChrome {
    // Windows share one mouse device, which counts clicks by window-local position, so a click in one
    // window carries into a press at the same spot in another. Clicks count from the press that
    // entered the current window.
    static WeakReference<TopLevel>? _runRoot;
    static int _runStart;

    public static void BeginDrag(Visual host, PointerPressedEventArgs e) {
        if (TopLevel.GetTopLevel(host) is not Window window) return;
        var clicks = ClicksIn(window, e);
        if (e.GetCurrentPoint(host).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;

        if (clicks == 2) {
            e.Handled = true;
            if (!window.CanResize || window.WindowState == WindowState.FullScreen) return;

            var action = OperatingSystem.IsMacOS() ? MacWindowPreferences.ReadTitleBarDoubleClickAction() : null;
            window.WindowState = DoubleClickState(window.WindowState, action);
            return;
        }

        window.BeginMoveDrag(e);
    }

    public static void Toggle(Window window, WindowState state) =>
        window.WindowState = window.WindowState == state ? WindowState.Normal : state;

    /// A pane header stands in for the title bar under Classic only; Modern's islands float below their own drag strip.
    public static void BeginHeaderDrag(Visual host, PointerPressedEventArgs e) {
        if (TopLevel.GetTopLevel(host) is { } top && top.Classes.Contains(DesktopModernChrome.ModernClass)) return;
        BeginDrag(host, e);
    }

    /// The press's click count within <paramref name="window"/>.
    static int ClicksIn(Window window, PointerPressedEventArgs e) {
        if (_runRoot is null) {
            InputElement.PointerPressedEvent.AddClassHandler<TopLevel>((root, args) => Track(root, args.ClickCount),
                RoutingStrategies.Tunnel, handledEventsToo: true);
            // This press has already tunnelled past the handler.
            Track(window, e.ClickCount);
        }
        return e.ClickCount - _runStart + 1;
    }

    static void Track(TopLevel root, int clickCount) {
        if (_runRoot is not null && _runRoot.TryGetTarget(out var current) && current == root) {
            if (clickCount == 1) _runStart = 1;
            return;
        }
        _runRoot = new(root);
        _runStart = clickCount;
    }

    internal static WindowState DoubleClickState(WindowState current, string? macAction) => macAction switch {
        "None" => current,
        "Minimize" => WindowState.Minimized,
        // Avalonia maps Maximized to native window zoom on macOS.
        _ => current == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized,
    };
}
