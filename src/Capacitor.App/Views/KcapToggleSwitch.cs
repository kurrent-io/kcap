using Avalonia.Automation.Peers;
using Avalonia.Controls;

namespace Capacitor.App.Views;

/// The app's on/off switch. Avalonia's own switch reports itself as a button, which Windows screen readers announce
/// as a plain button; this one reports a checkbox, the control type that carries the toggle state.
public class KcapToggleSwitch : ToggleSwitch {
    protected override Type StyleKeyOverride => typeof(ToggleSwitch);

    protected override AutomationPeer OnCreateAutomationPeer() => new KcapToggleSwitchAutomationPeer(this);
}
