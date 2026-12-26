namespace Capacitor.Models.Transcripts.Replay;

/// Joins recorded events into tool uses. Each source's events go in in stream order; a repeated one changes nothing. It
/// only reads: replaying an approval or a request answers no one and runs nothing.
public sealed class ToolReplay {
    readonly OrderedDictionary<RecordingSource, SourceLog> _sources = new();

    public void Add(RecordingSource source, CanonicalEvent evt) => Log(source).Add(evt);

    public void Add(RecordingSource source, IEnumerable<CanonicalEvent> events) {
        var log = Log(source);
        foreach (var evt in events) log.Add(evt);
    }

    /// Says what comes before the source's first event. A page from the middle of a recording has to say that it is one.
    public void SetStart(RecordingSource source, SourceStart start) => Log(source).Start = start;

    /// Says what follows the source's last event. Until then more may come.
    public void SetEnd(RecordingSource source, SourceEnd end) => Log(source).End = end;

    /// Everything known so far. A later event can still answer, correct or link what an earlier reading returned. A call keeps
    /// its key. A result with no call has its own until the call comes, and is then part of the call's row.
    public ToolHistory Read() {
        var references = new ReplayReferences(source => _sources.GetValueOrDefault(source), _sources.Values);
        var joins      = _sources.ToDictionary(s => s.Key, s => new SourceJoin(s.Value, references));
        var interrupts = InterruptJoin.Read(_sources.Values, joins, references);

        return new([.. joins.Values.SelectMany(j => j.Uses(interrupts))], interrupts, [.. _sources.Values.SelectMany(l => UsageLedger.Read(l, references))]) {
            Unresolved = references.Unresolved,
            Rejected   = references.Rejected,
        };
    }

    SourceLog Log(RecordingSource source) {
        if (!_sources.TryGetValue(source, out var log)) _sources[source] = log = new(source);
        return log;
    }
}
