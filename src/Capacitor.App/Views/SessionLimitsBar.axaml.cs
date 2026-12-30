using Avalonia;
using Avalonia.Controls;

namespace Capacitor.App.Views;

/// The session account's limits along the bottom of the session pane, with the full reading behind it.
public partial class SessionLimitsBar : UserControl {
    public static readonly StyledProperty<bool> OverNativeContentProperty =
        AvaloniaProperty.Register<SessionLimitsBar, bool>(nameof(OverNativeContent));

    public SessionLimitsBar() {
        InitializeComponent();
        PlacePanel();
        DetachedFromVisualTree += (_, _) => AccountLimitsButton.Flyout?.Hide();
    }

    /// Whether the pane above shows a page's web view, which draws over anything in the window's own layers.
    public bool OverNativeContent {
        get => GetValue(OverNativeContentProperty);
        set => SetValue(OverNativeContentProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
        base.OnPropertyChanged(change);
        if (change.Property == OverNativeContentProperty) PlacePanel();
        else if (change.Property == IsVisibleProperty && !IsVisible) AccountLimitsButton?.Flyout?.Hide();
    }

    /// An opaque native popup can show its background through the panel's rounded corners, so only a
    /// web view, which would hide the panel, calls for one.
    void PlacePanel() {
        var flyout = (Flyout)AccountLimitsButton.Flyout!;
        flyout.Hide();
        flyout.Popup.ShouldUseOverlayLayer = !OverNativeContent;
    }

    void OnOpened(object? sender, EventArgs e) => AccountLimitsScroll.Focus(InputModality.Method());
}
