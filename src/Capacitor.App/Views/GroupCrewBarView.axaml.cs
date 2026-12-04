using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;

namespace Capacitor.App.Views;

/// The crew bar above the composer while the session is a group.
public partial class GroupCrewBarView : UserControl {
    FlyoutBase? _openMenu;

    public GroupCrewBarView() {
        InitializeComponent();
    }

    void OnMenuOpened(object? sender, EventArgs e) => _openMenu = sender as FlyoutBase;

    void OnMenuItemClick(object? sender, RoutedEventArgs e) => FlyoutMenuItem.Click(_openMenu, sender, e);
}
