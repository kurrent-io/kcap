using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Capacitor.App.Views;

/// Whether the reader last pressed a key or a pointer. Focus the app moves on their behalf takes its method from
/// this, so the keyboard focus ring follows a key press and not a click. Code that moves focus never names
/// <see cref="NavigationMethod.Tab"/> or <see cref="NavigationMethod.Directional"/> itself: a handler reached
/// from a key press reads keyboard here anyway, and one a click can also reach would ring the control.
public static class InputModality {
    static bool _installed;

    public static void Install() {
        if (_installed) return;
        _installed = true;
        InputElement.KeyDownEvent.AddClassHandler<TopLevel>((_, _) => IsKeyboard = true, RoutingStrategies.Tunnel, handledEventsToo: true);
        InputElement.PointerPressedEvent.AddClassHandler<TopLevel>((_, _) => IsKeyboard = false, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    public static bool IsKeyboard { get; private set; } = true;

    public static NavigationMethod Method(NavigationMethod keyboard = NavigationMethod.Tab) =>
        IsKeyboard ? keyboard : NavigationMethod.Pointer;
}
