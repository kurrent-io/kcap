using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Capacitor.App.ViewModels.GroupChats;

namespace Capacitor.App.Views;

/// The "Continue with" panel. It closes once its attempt finishes; an attempt that failed resumes when it reopens.
public partial class ContinueWithFlyout : UserControl {
    ContinueWithViewModel? _attached;

    public ContinueWithFlyout() {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        _attached = DataContext as ContinueWithViewModel;
        if (_attached is null) return;
        _attached.Completed += Close;
        _attached.Opened();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        if (_attached is not null) _attached.Completed -= Close;
        _attached = null;
        base.OnDetachedFromVisualTree(e);
    }

    void Close() => this.FindLogicalAncestorOfType<Popup>()?.Close();
}
