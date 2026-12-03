namespace Capacitor.App.ViewModels;

/// A feed that signals its own changes and may page older lines; the chat reads it on the UI thread
/// and stops polling once its writer is done.
public interface IPagedTranscriptFeed : IChatTranscriptFeed {
    event Action? Changed;
    bool HasPendingChanges { get; }
    bool HasOlder { get; }
    /// An older page fetched but not yet read, so a request for it is already answered.
    bool HasUndrainedOlder => false;
    bool PrefetchesOlder { get; }
    /// Lines that span the whole conversation, so the run monitor keeps history.
    bool KeepsHistory => true;
    /// While the session is live the chat pages back to its start unasked, for the runs that started before the window.
    bool PagesBackWhileLive => true;
    /// A read that rebuilds rather than drains is taken off the UI thread.
    bool ReadsOffUiThread => false;
    bool RequestOlder();
}
