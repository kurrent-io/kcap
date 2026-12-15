using Avalonia.Controls;

namespace Capacitor.App.Views;

public partial class ComposerAccountButton : UserControl {
    public ComposerAccountButton() {
        InitializeComponent();
        // An opaque native popup can show its background through the panel's rounded corners.
        ((Flyout)AccountLimitsButton.Flyout!).Popup.ShouldUseOverlayLayer = true;
        DetachedFromVisualTree += (_, _) => AccountLimitsButton.Flyout?.Hide();
    }

    void OnOpened(object? sender, EventArgs e) => AccountLimitsScroll.Focus(InputModality.Method());
}
