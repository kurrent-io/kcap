using System.Windows.Input;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;

namespace Capacitor.App.Views;

/// A session title that is also its rename control. Assistive technology reaches the rename through
/// the Invoke pattern, since the title is text rather than a button.
public sealed class SessionTitleText : TextBlock {
    public static readonly StyledProperty<ICommand?> CommandProperty =
        AvaloniaProperty.Register<SessionTitleText, ICommand?>(nameof(Command));

    protected override Type StyleKeyOverride => typeof(TextBlock);

    public ICommand? Command {
        get => GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new SessionTitleTextAutomationPeer(this);
}

public sealed class SessionTitleTextAutomationPeer(SessionTitleText owner) : TextBlockAutomationPeer(owner), IInvokeProvider {
    public void Invoke() {
        EnsureEnabled();
        if (((SessionTitleText)Owner).Command is { } command && command.CanExecute(null)) command.Execute(null);
    }
}
