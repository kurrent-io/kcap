namespace Capacitor.App.ViewModels;

/// A feed that signals its own changes and may page older lines; the chat reads it on the UI thread
/// and stops polling once its writer is done.
public interface IPagedTranscriptFeed : IChatTranscriptFeed {
    event Action? Changed;
    bool HasPendingChanges { get; }
    bool HasOlder { get; }
    bool PrefetchesOlder { get; }
    /// Lines that span the whole conversation, so the run monitor keeps history.
    bool KeepsHistory => true;
    bool RequestOlder();
}
