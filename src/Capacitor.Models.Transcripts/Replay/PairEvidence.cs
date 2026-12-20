using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;

namespace Capacitor.Models.Transcripts.Replay;

/// Which call a result answers, where their call id does not say: one of the two names the other's event in its vendor's
/// block, because the schema has no field for it. Only a record's own block counts: a correction changes what a result says,
/// never whose it is.
static class PairEvidence {
    /// On a result, the event of its call. Empty when its call was not recorded before it.
    public const string Call = "call_event_id";

    /// On a call, the event of a result that came before it.
    public const string Result = "result_event_id";

    /// Null when it names none, and the empty id when it says that there is none or names nothing that can be one.
    public static Guid? Of(MapField<string, Struct> extensions, string field) =>
        extensions.Values.Select(b => b.Value(field)).FirstOrDefault(v => v is { HasStringValue: true }) is not { } named ? null
        : Guid.TryParse(named.StringValue, out var id) ? id : Guid.Empty;
}
