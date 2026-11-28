using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Capacitor.App.Platform.Mac;

namespace Capacitor.App.Views;

/// Handles presses on blank custom title-bar space. Buttons consume their own presses.
public static class WindowChrome {
    // Windows share one mouse device, which counts clicks by window-local position, so a click in one
    // window and a press at the same spot in another arrive as a double-click.
    static WeakReference<TopLevel>? _lastPress, _previousPress;

    public static void BeginDrag(Visual host, PointerPressedEventArgs e) {
        if (TopLevel.GetTopLevel(host) is not Window window) return;
        var followsPressHere = FollowsPressIn(window);
        if (e.GetCurrentPoint(host).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;

        if (e.ClickCount == 2 && followsPressHere) {
            e.Handled = true;
            if (!window.CanResize || window.WindowState == WindowState.FullScreen) return;

            var action = OperatingSystem.IsMacOS() ? MacWindowPreferences.ReadTitleBarDoubleClickAction() : null;
            window.WindowState = DoubleClickState(window.WindowState, action);
            return;
        }

        window.BeginMoveDrag(e);
    }

    /// Whether the press before this one, in any window, went to <paramref name="window"/>.
    static bool FollowsPressIn(Window window) {
        if (_lastPress is null) {
            // Registered on the first press here, which has already tunnelled past it, so that press is recorded by hand.
            InputElement.PointerPressedEvent.AddClassHandler<TopLevel>((root, _) => {
                _previousPress = _lastPress;
                _lastPress = new(root);
            }, RoutingStrategies.Tunnel, handledEventsToo: true);
            _lastPress = new(window);
            return false;
        }
        return _previousPress is not null && _previousPress.TryGetTarget(out var previous) && previous == window;
    }

    internal static WindowState DoubleClickState(WindowState current, string? macAction) => macAction switch {
        "None" => current,
        "Minimize" => WindowState.Minimized,
        // Avalonia maps Maximized to native window zoom on macOS.
        _ => current == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized,
    };
}
