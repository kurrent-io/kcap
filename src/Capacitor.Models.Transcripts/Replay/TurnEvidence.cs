using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;

namespace Capacitor.Models.Transcripts.Replay;

/// The turn a vendor's block names for a call or a result whose id alone does not say which belong together. The schema has
/// no field for it. Only a record's own block counts: a correction changes what a result says, never whose it is.
static class TurnEvidence {
    public const string Field = "turn_id";

    /// Null when it names none, and empty when it says that the turn is not known.
    public static string? Of(MapField<string, Struct> extensions) =>
        extensions.Values.Select(b => b.Value(Field)).FirstOrDefault(v => v is { HasStringValue: true })?.StringValue;
}
