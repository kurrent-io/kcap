using Row = Capacitor.Models.Transcripts.Replay.SourceJoin.Row;

namespace Capacitor.Models.Transcripts.Replay;

/// What one source recorded under one call id and one turn, in stream order. A record that names a turn is never of a call
/// that names another or none, so each turn is a history of its own. A result belongs to the one call waiting for it; when
/// two are, or none is, nothing says whose it is.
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
        if (_open.Count > 1) foreach (var row in _open) row.Gap = ToolUseGap.SharedCallId;
    }

    /// The call the result answers, or null when it stays a row of its own.
    public Row? Answer(Row result) {
        if (_open is [var call]) {
            call.Result = result.Result;
            call.Gap    = ToolUseGap.None;
            _open.Clear();
            return call;
        }

        result.Gap = _open.Count == 0 ? ToolUseGap.NoCall : ToolUseGap.SharedCallId;
        if (_open.Count == 0) _orphans.Add(result);
        return null;
    }

    /// Progress never replaces a final result, so one that arrives late is dropped.
    public void Report(CanonicalEvent progress) {
        if (_open is [var call]) call.Progress = progress;
        else if (_open.Count > 1) Unplaced.Add(progress);
        else if (_calls == 0) _early.Add(progress);
    }

    /// Joins halves that arrived in the wrong order, once the whole history is known: only when it has one call and one
    /// result, so no other pair is possible. Returns the rows that are now part of their call's.
    public IEnumerable<Row> Settle() {
        if (_calls == 1 && _open is [var call]) {
            if (_early.Count > 0) call.Progress ??= _early[^1];
            if (_orphans is [var early]) {
                call.Result = early.Result;
                return [early];
            }
        } else {
            Unplaced.AddRange(_early);
        }

        return [];
    }
}
