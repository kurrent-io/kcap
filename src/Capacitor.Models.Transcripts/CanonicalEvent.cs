using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema;

namespace Capacitor.Models.Transcripts;

/// One canonical event a projection derived from a transcript line. The payload is complete as
/// returned: a caller adds metadata around it, never fields inside it.
public sealed record CanonicalEvent(
        string          EventType,
        object          Payload,
        Guid            EventId,
        DateTimeOffset  Timestamp,
        string?         RecordTimestamp     = null,
        string?         CausedBy            = null,
        TokenUsage?     Usage               = null,
        bool            UsageIsEcho         = false,
        long?           CacheCreationTokens = null,
        IReadOnlyList<TranscriptAttachment>? Attachments = null
    ) {
    /// Metadata keys the vendor's stored events carry beside the common ones, each written verbatim.
    public IReadOnlyDictionary<string, string>? VendorMetadata { get; init; }

    /// Vendor metadata stored as a JSON number or boolean: each value is a long or a bool, written as is.
    public IReadOnlyDictionary<string, object>? VendorMetadataValues { get; init; }

    /// Usage the record reported again and that is left out of Usage, so that it is counted once.
    public TokenUsage? RepeatedUsage { get; init; }

    /// Goes with RepeatedUsage, as CacheCreationTokens does with Usage.
    public long? RepeatedCacheCreationTokens { get; init; }

    /// The record's own transcript line, set when that is not the line being projected: a vendor that
    /// holds a record until a later line completes it emits the record while projecting the later line,
    /// and the record is stored under the line it came from.
    public int? LineNumber { get; init; }
}

/// A whole extension block for one slug, to shallow-merge over what the target already holds.
public sealed record EventAmendment(Guid TargetEventId, string Slug, Struct Extension);

/// Usage to stamp onto earlier events of the same response cluster; the caller decides which
/// targets it still holds. Never persisted as itself. CacheCreationTokens rides beside Usage, as
/// on a CanonicalEvent, because the schema's usage has no slot for cache writes.
public sealed record UsageApplied(
        TokenUsage                Usage,
        Guid                      AnchorEventId,
        long?                     CacheCreationTokens,
        IReadOnlyList<UsageTarget> Targets
    );

public sealed record UsageTarget(Guid EventId, string EventType, string? ToolName, bool IsEcho);

/// <paramref name="MessageId"/> and <paramref name="BlockIndex"/> are what the id hashes besides the stream's scope, so
/// a receiver can derive the id itself rather than take it on trust.
public sealed record TranscriptAttachment(Guid Id, string FileName, string ContentType, byte[] Data, Guid MessageId, int BlockIndex);

/// What one line projects to. Rejected is set for a line that is not a JSON object (or is
/// unusable in a way the vendor names); both lists are then empty and no context state moved.
public sealed record ProjectionResult(
        IReadOnlyList<CanonicalEvent> Events,
        IReadOnlyList<EventAmendment> Amendments,
        string?                       Rejected = null
    ) {
    public static readonly ProjectionResult Empty = new([], []);

    /// When a record shows the vendor's process came back onto this transcript. Not an event: the
    /// server's stream takes that from the session-start hook, and the two must not diverge.
    public DateTimeOffset? RestartedAt { get; init; }

    public static ProjectionResult Of(IReadOnlyList<CanonicalEvent> events) => events.Count == 0 ? Empty : new(events, []);

    public static ProjectionResult Of(EventAmendment amendment) => new([], [amendment]);

    public static ProjectionResult Reject(string reason) => new([], [], reason);
}
