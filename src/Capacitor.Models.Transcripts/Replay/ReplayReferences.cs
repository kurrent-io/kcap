namespace Capacitor.Models.Transcripts.Replay;

/// Collects the references a reading could not apply, telling one whose target may still come from one that can never hold.
sealed class ReplayReferences(Func<RecordingSource, SourceLog?> log, IReadOnlyCollection<SourceLog> all) {
    readonly List<ReplayReference> _unresolved = [];
    readonly List<ReplayReference> _rejected   = [];

    public IReadOnlyList<ReplayReference> Unresolved => _unresolved;
    public IReadOnlyList<ReplayReference> Rejected   => _rejected;

    public SourceLog? Log(RecordingSource source) => log(source);

    public void Unresolve(RecordingSource source, CanonicalEvent evt, Guid? target, string reason) =>
        _unresolved.Add(new(source, evt.EventId, evt.EventType, target, reason));

    public void Reject(RecordingSource source, CanonicalEvent evt, Guid? target, string reason) =>
        _rejected.Add(new(source, evt.EventId, evt.EventType, target, reason));

    /// The target event when it is in <paramref name="source"/>. Otherwise records why not: an event is never taken from
    /// another source, where it can only be a mistake.
    /// <param name="recordedIn">The source <paramref name="evt"/> is in, when that is another one.</param>
    public CanonicalEvent? Target(SourceLog source, CanonicalEvent evt, Guid target, string field, RecordingSource? recordedIn = null) {
        if (source.Find(target) is { } found) return found;

        if (all.Any(other => other != source && other.Find(target) is not null)) Reject(recordedIn ?? source.Source, evt, target, $"{field}: other source");
        else Unresolve(recordedIn ?? source.Source, evt, target, field);
        return null;
    }
}
