using Capacitor.Cli.Core.Http;

namespace Capacitor.App.ViewModels;

/// Who a page comes from, as the person reading it is told. An id is never shown as a name.
public static class PageByline {
    const string Unnamed = "someone in your org";

    /// An editor can publish onto another person's page, so a version from anyone but the owner names both.
    public static string For(ArtefactDto page, ArtefactVersionDto? published) {
        var owner = page.IsOwner ? "you" : Named(page.OwnerDisplayName) ?? Unnamed;
        if (published?.PublishedBy is not { } publishedBy || IsOwner(page, publishedBy, published.PublishedByDisplayName))
            return $"Published by {owner}";
        return $"Published by {Named(published.PublishedByDisplayName) ?? Unnamed} · Owned by {owner}";
    }

    /// Null when the server gave no name: an older one sends none for any page.
    public static string? OwnerOf(ArtefactDto page) => page.IsOwner ? "You" : Named(page.OwnerDisplayName);

    /// One person can hold a linked older id beside their account's, and both resolve to the same name.
    static bool IsOwner(ArtefactDto page, string publishedBy, string? publisherName) =>
        publishedBy == page.OwnerUserId || (Named(publisherName) is { } name && name == Named(page.OwnerDisplayName));

    static string? Named(string? name) => string.IsNullOrWhiteSpace(name) ? null : name.Trim();
}
