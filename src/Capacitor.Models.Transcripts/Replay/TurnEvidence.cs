using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Replay;

/// The turn a vendor's block names for a call or a result. The schema has no field for it, and a call id can be used again
/// in a later turn.
static class TurnEvidence {
    public const string Field = "turn_id";

    public static string? Of(MapField<string, Struct> extensions) => extensions.Values.Select(b => b.Str(Field)).FirstOrDefault(t => t is { Length: > 0 });

    /// By the id of the result, which can have been told its turn by a correction.
    public static Dictionary<Guid, string> OfResults(IEnumerable<CanonicalEvent> events) {
        var turns = new Dictionary<Guid, string>();
        foreach (var evt in events) {
            var (id, turn) = evt.Payload switch {
                ToolResultReceived p => (evt.EventId, Of(p.Extensions)),
                ToolResultAmended p  => (Guid.TryParse(p.TargetEventId, out var target) ? target : default, Of(p.Extensions)),
                _                    => (default, null),
            };
            if (turn is not null) turns.TryAdd(id, turn);
        }

        return turns;
    }
}
