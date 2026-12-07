using Avalonia.Automation.Peers;

namespace Capacitor.App.Views;

/// Exposes a <see cref="KcapToggleSwitch"/> as a checkbox with the toggle pattern its base peer already provides.
public sealed class KcapToggleSwitchAutomationPeer(KcapToggleSwitch owner) : ToggleButtonAutomationPeer(owner) {
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.CheckBox;
}
