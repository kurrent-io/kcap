namespace Capacitor.App.Services;

/// A <c>kcap://{kind}/{id}?server={server}</c> link a kcap web page hands to the app. The server defines the shape
/// (its DesktopAppLink and the "Desktop app links" section of its API reference), so a change here is a change to
/// that contract.
public sealed record AppLink(string Kind, string Id, string RawId, Uri Server) {
    public const string Scheme = "kcap";

    public const string Sessions = "sessions";
    public const string Agents = "agents";
    public const string Pages = "pages";
    public const string WorkItems = "work-items";

    static readonly string[] Kinds = [Sessions, Agents, Pages, WorkItems];

    /// Null for anything but a link of a known kind, carrying one path segment and an http(s) server.
    public static AppLink? Parse(string? url) {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var link) || !string.Equals(link.Scheme, Scheme, StringComparison.OrdinalIgnoreCase))
            return null;

        var kind = Kinds.FirstOrDefault(k => string.Equals(k, link.Host, StringComparison.OrdinalIgnoreCase));
        if (kind is null) return null;

        var rawId = link.AbsolutePath.TrimStart('/');
        if (rawId.Length == 0 || rawId.Contains('/')) return null;
        // A decoded slash is kept: no such id opens in the app, but the web page it came from still does.
        var id = Uri.UnescapeDataString(rawId);

        if (ServerOf(link.Query) is not { } server) return null;

        return new AppLink(kind, id, rawId, server);
    }

    /// The kcap:// link among a launch's arguments: the operating system passes a link it opens the app for as one.
    public static string? FirstIn(IEnumerable<string> args) =>
        args.FirstOrDefault(arg => arg.StartsWith($"{Scheme}://", StringComparison.OrdinalIgnoreCase));

    /// The web page for this item, marked so it never hands the viewer back to the app.
    public string WebFallback() => $"{Server.AbsoluteUri.TrimEnd('/')}/{Kind}/{RawId}?open=web";

    /// Whether <paramref name="serverUrl"/> names the same server: scheme, host, port and the path a server under a
    /// prefix is served beneath.
    public bool IsOn(string? serverUrl) =>
        Uri.TryCreate(serverUrl, UriKind.Absolute, out var server)
     && string.Equals(server.Scheme, Server.Scheme, StringComparison.OrdinalIgnoreCase)
     && string.Equals(server.Host, Server.Host, StringComparison.OrdinalIgnoreCase)
     && server.Port == Server.Port
     && string.Equals(server.AbsolutePath.TrimEnd('/'), Server.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal);

    static Uri? ServerOf(string query) {
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)) {
            var separator = pair.IndexOf('=');
            if (separator < 0 || pair[..separator] != "server") continue;
            var value = Uri.UnescapeDataString(pair[(separator + 1)..].Replace('+', ' '));
            // A base address only: the web fallback appends the item's path and its own query to it.
            return Uri.TryCreate(value, UriKind.Absolute, out var server)
                && (server.Scheme == Uri.UriSchemeHttps || server.Scheme == Uri.UriSchemeHttp)
                && server.Query.Length == 0 && server.Fragment.Length == 0
                ? server
                : null;
        }
        return null;
    }
}
