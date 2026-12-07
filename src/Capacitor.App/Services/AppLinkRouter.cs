using Capacitor.Cli.Core;

namespace Capacitor.App.Services;

/// Opens a <c>kcap://</c> link in the app when the signed-in profile's server is the link's and the app can show the
/// item, and otherwise hands it back to the browser marked <c>open=web</c>, which stops it bouncing between the two.
/// Pages and work items have no view of their own in the app, so they always go back to the web.
/// <param name="tryOpenSession">Opens a session the app's rails already hold.</param>
/// <param name="tryOpenServerSession">Opens a session by its id from the server, held or not.</param>
/// <param name="tryOpenAgent">Opens a hosted agent the app holds.</param>
public sealed class AppLinkRouter(
        IUrlOpener browser, Func<string?> profileServerUrl,
        Func<string, bool> tryOpenSession, Func<string, bool> tryOpenServerSession, Func<string, bool> tryOpenAgent) {
    /// False for a URL that is not a kcap:// link, which nothing opens.
    public bool Open(string url) {
        if (AppLink.Parse(url) is not { } link) return false;

        if (!link.IsOn(profileServerUrl()) || !TryOpen(link)) browser.Open(link.WebFallback());
        return true;
    }

    bool TryOpen(AppLink link) {
        switch (link.Kind) {
            case AppLink.Sessions:
                var id = SessionIds.Canonical(link.Id)!;
                // The web route also takes a session's slug, which only the server resolves: a GUID is an id for sure.
                return tryOpenSession(id) || (Guid.TryParseExact(id, "N", out _) && tryOpenServerSession(id));
            case AppLink.Agents:
                return tryOpenAgent(link.Id);
            default:
                return false;
        }
    }
}
