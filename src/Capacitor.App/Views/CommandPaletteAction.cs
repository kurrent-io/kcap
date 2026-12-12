using System.Windows.Input;

namespace Capacitor.App.Views;

/// A palette command for a view action that has no command of its own. Availability is asked each
/// time the palette lists it and again when it runs, so it needs no change notification.
internal sealed class CommandPaletteAction(Action run, Func<bool>? canRun = null) : ICommand {
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => canRun?.Invoke() ?? true;
    public void Execute(object? parameter) {
        if (CanExecute(parameter)) run();
    }
}
