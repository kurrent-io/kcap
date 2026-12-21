using System.Reactive.Disposables.Fluent;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Capacitor.App.ViewModels;
using ReactiveUI.Avalonia.Reactive;
using ReactiveUI.Reactive;

namespace Capacitor.App.Views;

public partial class QuitAndStopDaemonWindow : ReactiveWindow<QuitAndStopDaemonViewModel> {
    public QuitAndStopDaemonWindow() {
        InitializeComponent();

        // A focused button presses itself on Enter whether or not it is the default. Space still presses it.
        StopButton.AddHandler(KeyDownEvent, (_, e) => e.Handled |= e.Key is Key.Enter, RoutingStrategies.Tunnel);

        this.WhenActivated(disposables => {
            ViewModel?.CloseRequested.Subscribe(_ => Close()).DisposeWith(disposables);
        });
    }

    // Only the user's own close is held while the stop runs; a quit closes the window either way.
    protected override void OnClosing(WindowClosingEventArgs e) {
        if (e.CloseReason == WindowCloseReason.WindowClosing && ViewModel?.IsStopping == true) e.Cancel = true;
        base.OnClosing(e);
    }

    void OnChromePointerPressed(object? sender, PointerPressedEventArgs e) => WindowChrome.BeginDrag(this, e);
}
