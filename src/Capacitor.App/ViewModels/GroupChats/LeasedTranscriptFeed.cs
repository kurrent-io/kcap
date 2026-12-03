namespace Capacitor.App.ViewModels.GroupChats;

/// A session's feed plus the access lease it reads under; disposing releases both.
internal sealed class LeasedTranscriptFeed(IPagedTranscriptFeed inner, IDisposable lease) : IPagedTranscriptFeed {
    public event Action? Changed {
        add => inner.Changed += value;
        remove => inner.Changed -= value;
    }

    public bool HasPendingChanges => inner.HasPendingChanges;
    public bool HasOlder => inner.HasOlder;
    public bool HasUndrainedOlder => inner.HasUndrainedOlder;
    public bool PrefetchesOlder => inner.PrefetchesOlder;
    public bool KeepsHistory => inner.KeepsHistory;
    public long? CurrentOffset => inner.CurrentOffset;
    public FeedRead ReadAppended() => inner.ReadAppended();
    public bool RequestOlder() => inner.RequestOlder();

    public void Dispose() {
        inner.Dispose();
        lease.Dispose();
    }
}
