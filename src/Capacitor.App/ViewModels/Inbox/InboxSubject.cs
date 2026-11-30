namespace Capacitor.App.ViewModels.Inbox;

/// <summary>The item a card is about. Url is absolute and openable, or null.</summary>
public sealed record InboxSubject(string Kind, string Title, string? Summary, string? Url) {
    public bool HasSummary => !string.IsNullOrWhiteSpace(Summary);
    public bool HasUrl     => Url is not null;
}
