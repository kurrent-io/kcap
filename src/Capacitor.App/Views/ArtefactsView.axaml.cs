using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;

namespace Capacitor.App.Views;

public partial class ArtefactsView : UserControl {
    FlyoutBase? _openMenu;

    public ArtefactsView() => InitializeComponent();

    void OnMenuOpened(object? sender, EventArgs e) => _openMenu = sender as FlyoutBase;

    void OnMenuItemClick(object? sender, RoutedEventArgs e) => FlyoutMenuItem.Click(_openMenu, sender, e);
}
