namespace Capacitor.App.ViewModels.GroupChats;

/// The user's question to one guest: a user message that names the guest it went to.
public sealed class GuestAskItem(string text, SenderLabel? sender, string recipientDisplay, string recipientVendor, ChatTimestamp? time)
        : ChatItemViewModel {
    public string Text { get; } = text;
    public SenderLabel Sender { get; } = sender ?? new SenderLabel(default, null);
    public string RecipientDisplay { get; } = recipientDisplay;
    public string RecipientVendor { get; } = recipientVendor;
    public string RecipientLabel => $"to {RecipientDisplay}";
    public ChatTimestamp? Time { get; } = time;
}
