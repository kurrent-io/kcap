namespace Capacitor.App.ViewModels;

/// Where a group chat's main agent changed: a divider across the chat, never part of a reply.
public sealed class MainSwitchItem(string text, string vendor) : ChatItemViewModel {
    public string Text { get; } = text;
    public string Vendor { get; } = vendor;
}
