using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Replay;

/// A result as its corrections leave it.
static class ToolResults {
    public static ToolUseResult Read(CanonicalEvent evt, IReadOnlyList<CanonicalEvent> amendments) {
        var result  = ToolResultCorrection.Apply((ToolResultReceived)evt.Payload, [.. amendments.Select(a => (ToolResultAmended)a.Payload)]);
        var outcome = result.HasOutcome && result.Outcome.Length > 0 ? result.Outcome : null;

        return new(evt.EventId, evt.Timestamp, result.Result) {
            Outcome    = outcome,
            Origin     = result.HasOrigin && result.Origin.Length > 0 ? result.Origin : null,
            Details    = ToolFactView.Of(result.Details, outcome, result.Result),
            Extensions = new Dictionary<string, Struct>(result.Extensions, StringComparer.Ordinal),
            Amendments = [.. amendments.Select(a => a.EventId)],
        };
    }
}
