using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;

namespace Capacitor.Models.Transcripts.Replay;

/// Which call a result answers, where their call id does not say: one of the two names the other's event. The schema has no
/// field for it, so it is a block of kcap's own, which no vendor's block can stand for. Only a record's own block counts: a
/// correction changes what a result says, never whose it is.
public static class PairEvidence {
    public const string Slug = "kcap_pair";

    /// On a result, the event of its call. Empty when its call was not recorded before it.
    public const string Call = "call_event_id";

    /// On a call, the event of a result that came before it.
    public const string Result = "result_event_id";

    /// What a block names that names nothing an event can have. Made here, so no history has an event with it.
    public static readonly Guid NoEvent = Guid.NewGuid();

    /// Null when it has no such block, the empty id when the block says that there is none, and <see cref="NoEvent"/> when what
    /// it says is no event's id.
    public static Guid? Of(MapField<string, Struct> extensions, string field) =>
        extensions.GetValueOrDefault(Slug) is not { } block ? null
        : block.Value(field) is not { HasStringValue: true } named ? NoEvent
        : named.StringValue.Length == 0 ? Guid.Empty
        : Guid.TryParse(named.StringValue, out var id) && id != Guid.Empty ? id : NoEvent;

    internal static void Name(MapField<string, Struct> extensions, string field, string? eventId) {
        if (eventId is null) return;

        var block = new Struct();
        block.Fields[field] = Value.ForString(eventId);
        extensions[Slug] = block;
    }
}
