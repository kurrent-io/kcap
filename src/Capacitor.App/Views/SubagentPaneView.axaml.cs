using Avalonia.Controls;

namespace Capacitor.App.Views;

public partial class SubagentPaneView : UserControl {
    public SubagentPaneView() {
        InitializeComponent();
        ModernHeaderOverlap.Attach(this, HeaderOverlay, banner: null, SubagentChat);
    }
}
