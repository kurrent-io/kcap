using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Replay;

/// Pairs one source's calls with their results and progress.
sealed class SourceJoin {
    readonly SourceLog              _log;
    readonly ReplayReferences       _references;
    readonly List<Row>              _rows     = [];
    readonly Dictionary<Guid, Row>  _byResult = [];
    readonly ILookup<string, Row>   _calls;

    public SourceJoin(SourceLog log, ReplayReferences references) {
        _log        = log;
        _references = references;

        var ids = new Dictionary<string, CallIdHistory>(StringComparer.Ordinal);
        foreach (var evt in log.Events) {
            switch (evt.Payload) {
                case AssistantToolCallsGenerated p:
                    for (var slot = 0; slot < p.ToolCalls.Count; slot++) {
                        var call = p.ToolCalls[slot];
                        var row  = new Row(new(log.Source, evt.EventId, slot), evt) { Call = ToolFactView.Of(call), Names = PairEvidence.Of(call.Extensions, PairEvidence.Result) };
                        _rows.Add(row);
                        if (call.CallId.Length == 0) row.Gap = ToolUseGap.NoCallId;
                        else History(call.CallId).Request(row);
                    }

                    foreach (var id in p.ToolCalls.Select(c => c.CallId).Where(id => id.Length > 0).Distinct()) History(id).Claim(evt.EventId);
                    break;
                case ToolResultReceived p:
                    var answer = new Row(new(log.Source, evt.EventId, 0), evt) { Result = evt, Names = PairEvidence.Of(p.Extensions, PairEvidence.Call) };
                    if (p.CallId.Length == 0) answer.Gap = ToolUseGap.NoCallId;
                    var answered = p.CallId.Length == 0 ? null : History(p.CallId).Answer(answer);
                    if (answered is null) _rows.Add(answer);
                    break;
                case ToolProgressReported p when ToolFactCheck.Fault(p, evt.EventId) is { } fault:
                    references.Reject(log.Source, evt, null, fault);
                    break;
                case ToolProgressReported p:
                    History(p.CallId).Report(evt);
                    break;
            }
        }

        foreach (var paired in ids.Values.SelectMany(h => h.Settle(log.Start))) _rows.Remove(paired);
        foreach (var report in ids.Values.SelectMany(h => h.Unplaced)) references.Unresolve(log.Source, report, null, "call_id");
        foreach (var row in _rows)
            if (row.Result is { } result) _byResult[result.EventId] = row;
        _calls = _rows.Where(r => r.Call is { CallId.Length: > 0 }).ToLookup(r => r.Call!.CallId, StringComparer.Ordinal);

        Amend();
        return;

        CallIdHistory History(string callId) {
            if (!ids.TryGetValue(callId, out var history)) ids[callId] = history = new();
            return history;
        }
    }

    /// The one call that ever had this id here; null when there is none or several. When the source's start is cut an earlier
    /// call can have had it too, so then it is only one from before <paramref name="evt"/>.
    public ToolUseKey? OnlyCall(string callId, Guid evt) =>
        _calls[callId].Take(2).ToList() is [var only] && (_log.Start == SourceStart.Whole || _log.IsBefore(only.Key.EventId, evt)) ? only.Key : null;

    public IEnumerable<ToolUse> Uses(IReadOnlyList<ToolInterrupt> interrupts) {
        var parents = ParentLinks.Read(_log, _references);
        var about   = interrupts.Where(i => i.Call is not null).ToLookup(i => i.Call!);

        return _rows.Select(row => {
            var result = row.Result is { } evt ? ToolResults.Read(evt, row.Amendments) : null;
            return new ToolUse(row.Key) {
                Call       = row.Call,
                At         = row.Event.Timestamp,
                State      = result is not null ? ToolUseState.Answered : _log.End switch {
                    SourceEnd.Ended => ToolUseState.Missing,
                    SourceEnd.Cut   => ToolUseState.Unavailable,
                    _               => ToolUseState.Pending,
                },
                Gap        = row.Gap,
                Progress   = row.Progress is { } p ? new(p.EventId, p.Timestamp, ((ToolProgressReported)p.Payload).Content) : null,
                Result     = result,
                Endpoint   = ToolEndpoint.Of(row.Call, result?.Details?.Mcp),
                Parent     = parents.GetValueOrDefault(row.Key),
                Interrupts = [.. about[row.Key]],
            };
        });
    }

    void Amend() {
        foreach (var evt in _log.Events) {
            if (evt.Payload is not ToolResultAmended amendment) continue;

            if (ToolFactCheck.Fault(amendment, evt.EventId) is { } fault) {
                _references.Reject(_log.Source, evt, null, fault);
                continue;
            }

            var target = Guid.Parse(amendment.TargetEventId);
            if (_references.Target(_log, evt, target, "target_event_id") is null) continue;

            if (_byResult.TryGetValue(target, out var row)) row.Amendments.Add(evt);
            else _references.Reject(_log.Source, evt, target, "target_event_id: not a result");
        }
    }

    /// A row while its source is being read. The first event is the call's, or the result's when no call is known.
    internal sealed class Row(ToolUseKey key, CanonicalEvent evt) {
        public ToolUseKey           Key        => key;
        public CanonicalEvent       Event      => evt;
        public ToolCallInfo?        Call       { get; init; }
        /// The event its own record says is the other half; the empty id when it says that there is none.
        public Guid?                Names      { get; init; }
        public CanonicalEvent?      Result     { get; set; }
        public CanonicalEvent?      Progress   { get; set; }
        public ToolUseGap           Gap        { get; set; }
        public List<CanonicalEvent> Amendments { get; } = [];
    }
}
