using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Replay;

/// Pairs each recorded request for a decision with its answer and finds the call it was about.
static class InterruptJoin {
    /// A child's request is recorded in the root's stream as well as its own, and both copies name the child.
    readonly record struct RequestKey(RecordingSource Asked, string RequestId);

    public static IReadOnlyList<ToolInterrupt> Read(IEnumerable<SourceLog> logs, IReadOnlyDictionary<RecordingSource, SourceJoin> joins, ReplayReferences references) {
        var asked    = new OrderedDictionary<RequestKey, ToolInterrupt>();
        var resolved = new Dictionary<RequestKey, (RecordingSource Source, CanonicalEvent Event)>();

        foreach (var log in logs)
            foreach (var evt in log.Events) {
                switch (evt.Payload) {
                    case InterruptIssued { RequestId.Length: > 0 } p:
                        var issued = new ToolInterrupt(log.Source, evt.EventId, p);
                        var key    = new RequestKey(Owner(log.Source, p.AgentId), p.RequestId);
                        // The copy in the stream that asked is the one that can name its own call.
                        if (!asked.TryGetValue(key, out var known) || known.Source != key.Asked && log.Source == key.Asked) asked[key] = issued;
                        break;
                    case InterruptResolved { RequestId.Length: > 0 } p:
                        var answered = new RequestKey(Owner(log.Source, p.AgentId), p.RequestId);
                        if (!resolved.TryAdd(answered, (log.Source, evt)) && resolved[answered].Source == log.Source)
                            references.Reject(log.Source, evt, null, "request_id: already resolved");
                        break;
                    case InterruptIssued or InterruptResolved:
                        references.Reject(log.Source, evt, null, "request_id");
                        break;
                }
            }

        foreach (var (key, (source, evt)) in resolved)
            if (!asked.ContainsKey(key)) references.Unresolve(source, evt, null, "request_id");

        return [.. asked.Select(a => a.Value with {
            Resolved = resolved.TryGetValue(a.Key, out var answer) ? (InterruptResolved)answer.Event.Payload : null,
            Call     = CallOf(a.Key.Asked, a.Value, joins, references),
        })];
    }

    static RecordingSource Owner(RecordingSource source, string agentId) => agentId.Length == 0 ? source : source with { AgentId = agentId };

    /// By the event and slot when the request names them, unless its call id is another's, else by a call id that source used for one call only.
    static ToolUseKey? CallOf(RecordingSource asked, ToolInterrupt interrupt, IReadOnlyDictionary<RecordingSource, SourceJoin> joins, ReplayReferences references) {
        var issued = interrupt.Issued;
        var evt    = new CanonicalEvent(CanonicalEventTypes.InterruptIssued, issued, interrupt.EventId, default);
        if (ToolFactCheck.Fault(issued, interrupt.EventId) is { } fault) {
            references.Reject(interrupt.Source, evt, null, fault);
            return null;
        }

        if (!issued.HasCallEventId) return issued.HasCallId && joins.TryGetValue(asked, out var join) ? join.OnlyCall(issued.CallId, interrupt.EventId) : null;

        var target = Guid.Parse(issued.CallEventId);
        if (references.Log(asked) is not { } log) {
            references.Unresolve(interrupt.Source, evt, target, "call_event_id");
            return null;
        }

        if (references.Target(log, evt, target, "call_event_id", interrupt.Source) is null) return null;
        if (log.Call(target, issued.CallIndex) is not { } call) references.Reject(interrupt.Source, evt, target, "call_event_id: no such call");
        else if (issued.HasCallId && log.CallId(call) != issued.CallId) references.Reject(interrupt.Source, evt, target, "call_id: another call");
        else return call;

        return null;
    }
}
