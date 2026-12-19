using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Replay;

/// Reads which call each call ran inside, from the records that say so.
static class ParentLinks {
    public static Dictionary<ToolUseKey, ToolUseKey> Read(SourceLog log, ReplayReferences references) {
        var links   = new Dictionary<ToolUseKey, ToolUseKey>();
        var sources = new Dictionary<ToolUseKey, CanonicalEvent>();

        foreach (var evt in log.Events) {
            if (evt.Payload is not AssistantToolCallsGenerated calls) continue;

            for (var slot = 0; slot < calls.ToolCalls.Count; slot++) {
                if (calls.ToolCalls[slot].Invocation?.ParentCall is not { } parent) continue;

                if (!(parent.HasCallIndex && Guid.TryParse(parent.CallEventId, out var target))) {
                    references.Reject(log.Source, evt, null, "parent_call");
                    continue;
                }

                if (references.Target(log, evt, target, "parent_call") is null) continue;

                if (log.Call(target, parent.CallIndex) is not { } key) {
                    references.Reject(log.Source, evt, target, "parent_call: no such call");
                    continue;
                }

                var child = new ToolUseKey(log.Source, evt.EventId, slot);
                links[child]   = key;
                sources[child] = evt;
            }
        }

        foreach (var child in links.Keys.Where(k => IsInCycle(links, k)).ToList()) {
            references.Reject(log.Source, sources[child], links[child].EventId, "parent_call: cycle");
            links.Remove(child);
        }

        return links;
    }

    static bool IsInCycle(Dictionary<ToolUseKey, ToolUseKey> links, ToolUseKey start) {
        var seen = new HashSet<ToolUseKey>();
        for (var at = start; links.TryGetValue(at, out var parent); at = parent) {
            if (parent == start) return true;
            if (!seen.Add(parent)) return false;
        }

        return false;
    }
}
