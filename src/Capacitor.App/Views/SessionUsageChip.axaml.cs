using Avalonia;
using Avalonia.Controls;

namespace Capacitor.App.Views;

/// The session's usage in the title bar, shown while the work-context pane is hidden. A click opens
/// the same usage card the pane shows.
public partial class SessionUsageChip : UserControl {
    public SessionUsageChip() {
        InitializeComponent();
        IsVisible = false;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
        base.OnPropertyChanged(change);
        if (change.Property == ChatReadingColumn.ContextHiddenProperty) {
            IsVisible = change.GetNewValue<bool>();
            if (!IsVisible) UsageChipButton?.Flyout?.Hide();
        }
    }
}
