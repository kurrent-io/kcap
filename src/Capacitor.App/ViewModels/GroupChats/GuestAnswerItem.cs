namespace Capacitor.App.ViewModels.GroupChats;

/// A guest's answer to a question, under the guest's own name; never part of the main's reply. The tag shows only where
/// the guest's vendor enforces a read-only answer.
public sealed class GuestAnswerItem(Guid turnId, string text, string authorDisplay, string vendor, bool readOnlyEnforced, ChatTimestamp? time)
        : ChatItemViewModel {
    public const string Enforced = "Read-only";

    public Guid TurnId { get; } = turnId;
    public string Text { get; } = text;
    public string AuthorDisplay { get; } = authorDisplay;
    public string Vendor { get; } = vendor;
    public string? ReadOnlyTag { get; } = readOnlyEnforced ? Enforced : null;
    public bool HasReadOnlyTag => ReadOnlyTag is not null;
    public string AccessibleName => $"Answer from {AuthorDisplay}";
    public ChatTimestamp? Time { get; } = time;
}
