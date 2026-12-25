using Capacitor.Cli.Core.Http;

namespace Capacitor.Cli.Core.Pages;

/// One read of a page's HTML at a pinned version.
public abstract record PageContentRead {
    PageContentRead() { }

    public sealed record Found(ArtefactDto Page, int Version, string Html) : PageContentRead {
        /// The record of the version read; null from a server that does not list it.
        public ArtefactVersionDto? Published { get; init; }
    }
    public sealed record NotFound : PageContentRead;
    public sealed record SignedOut : PageContentRead;
    public sealed record Unreachable : PageContentRead;
}
