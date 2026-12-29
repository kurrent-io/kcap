using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Capacitor.App.ViewModels;

namespace Capacitor.App.Views;

/// The ended session's composer, which reads and types like a live session's. DataContext is supplied by the host.
public partial class HandoffComposerView : UserControl {
    readonly Composer _composer;

    public HandoffComposerView() {
        InitializeComponent();
        _composer = Composer.Attach(HandoffCard, HandoffInput, HandoffAttachButton);
        HandoffInput.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
    }

    internal Task? PendingIntakeForTesting => _composer.PendingIntakeForTesting;

    internal void FocusComposer() => HandoffInput.Focus();

    void OnComposerOverflowChanged(object? sender, ScrollChangedEventArgs e) => ComposerOverflow.Update(sender, e);

    /// A send keeps the caret in the prompt, so a failure's reason reads beside the text to fix.
    void OnSendClick(object? sender, RoutedEventArgs e) => FocusComposer();

    /// A bare Enter is always consumed: it sends when the composer can send, and otherwise leaves the text and the
    /// line that says why. Shift+Enter falls through to the TextBox's own newline.
    void OnInputKeyDown(object? sender, KeyEventArgs e) {
        if (e.Key != Key.Enter) return;
        if (_composer.IsComposing) {
            // The input method owns Enter during preedit: it commits the candidate, never the draft.
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;
        e.Handled = true;
        // Through ICommand, which routes a fault to ThrownExceptions; a bare subscription would rethrow it.
        if (DataContext is HandoffComposerViewModel { SendCommand: ICommand send } && send.CanExecute(null)) send.Execute(null);
    }
}
