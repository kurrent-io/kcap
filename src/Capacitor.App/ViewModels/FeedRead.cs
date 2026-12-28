using Capacitor.Cli.Core;

namespace Capacitor.App.ViewModels;

/// What one poll drained. A Reset carries the rebuilt source's replayed lines and SnapshotOffset
/// names where that history ends, so a send is rebased past the replay yet can still be
/// acknowledged by anything that arrived after it.
public sealed record FeedRead(FeedStatus Status, IReadOnlyList<ProjectedLine> Lines, long? SnapshotOffset = null, string? Failure = null) {
    // A remote range must still belong to the access grant that admitted its rows.
    internal int? CopyRevision { get; init; }
    internal string? SourceStamp { get; init; }

    /// Run signals the feed read outside its lines, applied after them.
    public IReadOnlyList<RunSignal> Runs { get; init; } = [];
    /// Lines from before everything the feed delivered so far, oldest first; they go above the rows on screen.
    public IReadOnlyList<ProjectedLine> Older { get; init; } = [];
    /// Events before the oldest one delivered that the reader can still page in; null for a feed that does not page.
    internal long? Earlier { get; init; }
}
