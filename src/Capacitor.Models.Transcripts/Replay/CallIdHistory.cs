using Row = Capacitor.Models.Transcripts.Replay.SourceJoin.Row;

namespace Capacitor.Models.Transcripts.Replay;

/// What one source recorded under one call id, in stream order. A call and a result belong together when one names the
/// other's event. When neither names any, the result is of the one call waiting for it; when two are, nothing says whose it
/// is.
sealed class CallIdHistory {
    readonly List<Row>            _open    = [];
    readonly List<Row>            _orphans = [];
    readonly List<Row>            _paired  = [];
    readonly List<CanonicalEvent> _early   = [];

    int _calls;

    /// Progress that could be given to no call.
    public List<CanonicalEvent> Unplaced { get; } = [];

    public void Request(Row call) {
        _calls++;
        _open.Add(call);
    }

    /// Gives the calls of one event the results that named it before it came. One that comes after it and names no call is
    /// then of another.
    public void Claim(Guid callEvent) {
        if (_open.FindAll(c => c.Key.EventId == callEvent) is [var call] && _orphans.Find(r => r.Names == callEvent) is { } result) Join(call, result);
    }

    /// The call the result answers, or null when it stays a row of its own.
    public Row? Answer(Row result) {
        var call = (result.Names is { } named ? _open.FindAll(c => c.Key.EventId == named) : _open) is [var only] ? only : null;
        if (call is not null) {
            Pair(call, result);
            return call;
        }

        if (result.Names is null && _open.Count > 0) {
            Share();
            result.Gap = ToolUseGap.SharedCallId;
        } else {
            result.Gap = ToolUseGap.NoCall;
            _orphans.Add(result);
        }

        return null;
    }

    /// Progress never replaces a final result, so one that arrives late is dropped.
    public void Report(CanonicalEvent progress) {
        if (_open is [var call]) {
            call.Progress = progress;
        } else if (_open.Count > 1) {
            Share();
            Unplaced.Add(progress);
        } else if (_calls == 0) {
            _early.Add(progress);
        }
    }

    /// Joins halves that arrived in the wrong order, once the whole history is known: a result whose call names it, and those
    /// that name nothing when there is one call and one result, so no other pair is possible. Returns the rows that are now
    /// part of their call's.
    /// <param name="start">After a cut one, what came before the only call here can be of an earlier one that isn't.</param>
    public List<Row> Settle(SourceStart start) {
        var isOnlyCall = _calls == 1 && start == SourceStart.Whole;
        if (isOnlyCall && _open is [var waiting] && _early.Count > 0) waiting.Progress ??= _early[^1];
        else Unplaced.AddRange(_early);

        foreach (var call in _open.ToList()) {
            var early = _orphans.Find(r => r.Names == Guid.Empty && call.Names == r.Key.EventId);
            if (early is null && isOnlyCall && call.Names is null && _orphans.FindAll(r => r.Names is null) is [var only]) early = only;
            if (early is not null) Join(call, early);
        }

        return _paired;
    }

    void Join(Row call, Row early) {
        Pair(call, early);
        _orphans.Remove(early);
        _paired.Add(early);
    }

    void Pair(Row call, Row result) {
        call.Result = result.Result;
        call.Gap    = ToolUseGap.None;
        _open.Remove(call);
    }

    void Share() {
        foreach (var call in _open) call.Gap = ToolUseGap.SharedCallId;
    }
}
