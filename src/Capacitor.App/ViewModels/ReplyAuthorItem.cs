namespace Capacitor.App.ViewModels;

/// Which agent wrote the group chat reply below it; it opens that reply.
public sealed class ReplyAuthorItem(string label, string vendor) : ChatItemViewModel {
    public string Label { get; } = label;
    public string Vendor { get; } = vendor;
    public string AccessibleName => $"Reply from {Label}";
}
