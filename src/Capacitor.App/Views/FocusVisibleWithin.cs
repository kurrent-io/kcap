using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Capacitor.App.Views;

/// A <c>:focus-within</c> that a click does not turn on. While enabled, the owner carries the
/// <see cref="Class"/> style class when the focused control inside it shows its keyboard focus ring, or
/// takes typed text, which shows focus however it got it. Clicking a button, a scroller or selectable text
/// inside leaves the owner as it was.
public static class FocusVisibleWithin {
    public const string Class = "focusVisibleWithin";

    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsEnabled", typeof(FocusVisibleWithin));

    static FocusVisibleWithin() {
        IsEnabledProperty.Changed.AddClassHandler<Control>(OnEnabledChanged);
        InputElement.IsKeyboardFocusWithinProperty.Changed.AddClassHandler<Control>(OnFocusWithinChanged);
    }

    public static bool GetIsEnabled(Control control) => control.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(Control control, bool value) => control.SetValue(IsEnabledProperty, value);

    static void OnEnabledChanged(Control owner, AvaloniaPropertyChangedEventArgs e) {
        owner.RemoveHandler(InputElement.GotFocusEvent, OnGotFocus);
        owner.Classes.Set(Class, false);
        if (e.GetNewValue<bool>()) owner.AddHandler(InputElement.GotFocusEvent, OnGotFocus, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    // The focused control has updated its own pseudo-classes by the time its GotFocus reaches the owner.
    static void OnGotFocus(object? sender, FocusChangedEventArgs e) {
        if (sender is Control owner) owner.Classes.Set(Class, e.Source is TextBox || e.Source is StyledElement { Classes: var classes } && classes.Contains(":focus-visible"));
    }

    static void OnFocusWithinChanged(Control owner, AvaloniaPropertyChangedEventArgs e) {
        if (!e.GetNewValue<bool>() && GetIsEnabled(owner)) owner.Classes.Set(Class, false);
    }
}
