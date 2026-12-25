namespace Capacitor.Models.Transcripts;

/// Per-stream state a projection keeps between lines. The caller owns one per stream and calls
/// BeginBatch at every batch boundary; what a vendor clears there is the vendor's to define.
public abstract class TranscriptContext {
    public virtual void BeginBatch() { }

    /// The caller stored an event this context's projection returned, or found it already stored.
    /// Only a vendor whose output depends on what is stored keeps it; the caller reports every
    /// event, for every vendor, never only the ones it expects to matter.
    public virtual void MarkPersisted(Guid eventId) { }

    /// The version of the entries SaveState writes, or null for a vendor whose context cannot be put down and taken up
    /// again. It goes up whenever an entry's meaning does, or the projection starts to keep something new between lines:
    /// a context restored from the older entries would project the next line differently, and nothing would say so.
    public virtual int? StateVersion => null;

    /// Writes everything the context holds between two lines. One entry for each thing kept, rather than one for a
    /// collection of them, so a caller that stores only what changed writes little per line.
    public virtual void SaveState(IDictionary<string, string> state) { }

    /// Puts a new context where the one that wrote <paramref name="state"/> was, at the same StateVersion. Throws
    /// FormatException for entries it cannot read.
    public virtual void RestoreState(IReadOnlyDictionary<string, string> state) { }
}
