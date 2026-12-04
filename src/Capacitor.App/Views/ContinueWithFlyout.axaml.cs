using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Capacitor.App.ViewModels.GroupChats;

namespace Capacitor.App.Views;

/// The panel that lets another agent continue the work. It closes once its attempt finishes; an attempt that failed resumes
/// when it reopens.
public partial class ContinueWithFlyout : UserControl {
    ContinueWithViewModel? _attached;

    public ContinueWithFlyout() {
        InitializeComponent();
    }

    bool _onScreen;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        _onScreen = true;
        Attach();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        _onScreen = false;
        Detach();
        base.OnDetachedFromVisualTree(e);
    }

    /// A flyout's content is attached before its DataContext binding resolves, so the model is picked up when it arrives.
    protected override void OnDataContextChanged(EventArgs e) {
        base.OnDataContextChanged(e);
        if (!_onScreen) return;
        Detach();
        Attach();
    }

    void Attach() {
        _attached = DataContext as ContinueWithViewModel;
        if (_attached is null) return;
        _attached.Completed += Close;
        _attached.Opened();
    }

    void Detach() {
        if (_attached is not null) _attached.Completed -= Close;
        _attached = null;
    }

    void Close() {
        var popup = (TopLevel.GetTopLevel(this) as PopupRoot)?.Parent as Popup ?? this.FindLogicalAncestorOfType<Popup>();
        popup?.Close();
    }
}
