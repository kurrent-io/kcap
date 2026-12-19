using Row = Capacitor.Models.Transcripts.Replay.SourceJoin.Row;

namespace Capacitor.Models.Transcripts.Replay;

/// Everything one source recorded under one call id, in stream order. A result belongs to the call that is waiting for one
/// and names the same turn, or like it names none; when two do, or none does, nothing says whose it is.
sealed class CallIdHistory {
    readonly List<Row>            _open    = [];
    readonly List<Row>            _orphans = [];
    readonly List<CanonicalEvent> _early   = [];

    int _calls;

    /// Progress that could be given to no call.
    public List<CanonicalEvent> Unplaced { get; } = [];

    public void Request(Row call) {
        _calls++;
        _open.Add(call);
        Share(Waiting(call.Turn));
    }

    /// The call the result answers, or null when it stays a row of its own.
    public Row? Answer(Row result) {
        var waiting = Waiting(result.Turn);
        if (waiting is [var call]) {
            call.Result = result.Result;
            call.Gap    = ToolUseGap.None;
            _open.Remove(call);
            return call;
        }

        Share(waiting);
        result.Gap = waiting.Count == 0 ? ToolUseGap.NoCall : ToolUseGap.SharedCallId;
        if (waiting.Count == 0) _orphans.Add(result);
        return null;
    }

    List<Row> Waiting(string? turn) => _open.FindAll(c => c.Turn == turn);

    static void Share(List<Row> waiting) {
        if (waiting.Count < 2) return;

        foreach (var row in waiting) row.Gap = ToolUseGap.SharedCallId;
    }

    /// Progress never replaces a final result, so one that arrives late is dropped.
    public void Report(CanonicalEvent progress) {
        if (_open is [var call]) call.Progress = progress;
        else if (_open.Count > 1) Unplaced.Add(progress);
        else if (_calls == 0) _early.Add(progress);
    }

    /// Joins halves that arrived in the wrong order, once the whole history is known: only when the id was used for one
    /// call and one result, so no other pair is possible. A result that names another turn than the call is of one that was
    /// never recorded. Returns the rows that are now part of their call's.
    public IEnumerable<Row> Settle() {
        if (_calls == 1 && _open is [var call]) {
            if (_early.Count > 0) call.Progress ??= _early[^1];
            if (_orphans is [var early] && call.Turn == early.Turn) {
                call.Result = early.Result;
                return [early];
            }
        } else {
            Unplaced.AddRange(_early);
        }

        return [];
    }
}
