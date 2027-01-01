using Capacitor.Cli.Core.Http;

namespace Capacitor.App.ViewModels;

/// Who a page comes from, as the person reading it is told. An id is never shown as a name.
public static class PageByline {
    const string Unnamed = "someone in your org";

    /// An editor can publish onto another person's page, so the owner is named as the publisher only when the ids match. Equal
    /// names prove nothing: two people can share one. A version with no known publisher names the owner alone.
    public static string For(ArtefactDto page, ArtefactVersionDto? published) {
        var owner = page.IsOwner ? "you" : Named(page.OwnerName) ?? Unnamed;
        if (published?.PublishedBy is not { } publishedBy) return $"Owned by {owner}";
        return publishedBy == page.OwnerUserId
            ? $"Published by {(page.IsOwner ? owner : Named(page.OwnerName) ?? Named(published.PublishedByDisplayName) ?? Unnamed)}"
            : $"Published by {Named(published.PublishedByDisplayName) ?? Unnamed} · Owned by {owner}";
    }

    /// Null when the server gave no name: an older one sends none for any page.
    public static string? OwnerOf(ArtefactDto page) => page.IsOwner ? "You" : Named(page.OwnerName);

    static string? Named(string? name) => string.IsNullOrWhiteSpace(name) ? null : name.Trim();
}
