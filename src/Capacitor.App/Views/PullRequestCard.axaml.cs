using Avalonia.Controls;
using Capacitor.App.ViewModels;

namespace Capacitor.App.Views;

public partial class PullRequestCard : UserControl {
    public PullRequestCard() => InitializeComponent();

    void OnSelectorOpened(object? sender, EventArgs e) => (DataContext as PullRequestContextViewModel)?.ProbeChoices();
}
