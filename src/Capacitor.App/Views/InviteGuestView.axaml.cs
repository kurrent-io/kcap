using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Capacitor.App.ViewModels.GroupChats;

namespace Capacitor.App.Views;

/// The Invite panel. It closes once the server accepts an invite; a refused one stays open with its reason. Closing it
/// drops an @ ask not yet confirmed.
public partial class InviteGuestView : UserControl {
    InviteChoicesViewModel? _attached;
    bool _onScreen;

    public InviteGuestView() {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        _onScreen = true;
        Attach();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        _onScreen = false;
        _attached?.Closed();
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
        _attached = DataContext as InviteChoicesViewModel;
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
