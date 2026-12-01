using Avalonia;
using Avalonia.Controls;
using Capacitor.App.ViewModels.GroupChats;

namespace Capacitor.App.Views;

/// The "Continue with" panel. Each time it opens, the view model starts a fresh attempt with new ids.
public partial class ContinueWithFlyout : UserControl {
    public ContinueWithFlyout() {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        (DataContext as ContinueWithViewModel)?.Opened();
    }
}
