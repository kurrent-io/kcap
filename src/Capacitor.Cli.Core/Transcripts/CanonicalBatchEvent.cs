using System.Text.Json;
using System.Text.Json.Serialization;

namespace Capacitor.Cli.Core.Transcripts;

/// <summary>One canonical event and the named fields the server builds its stored metadata from. There is no
/// free-form metadata: anything else the server stores beside the event, it sets itself.</summary>
public sealed record CanonicalBatchEvent {
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    /// The payload in the JSON form the server stores.
    [JsonPropertyName("payload")]
    public required JsonElement Payload { get; init; }

    [JsonPropertyName("event_id")]
    public required Guid EventId { get; init; }

    /// The source line the event is stored under.
    [JsonPropertyName("line")]
    public required int Line { get; init; }

    [JsonPropertyName("timestamp")]
    public required DateTimeOffset Timestamp { get; init; }

    /// The record's own timestamp, as written.
    [JsonPropertyName("record_timestamp")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecordTimestamp { get; init; }

    [JsonPropertyName("caused_by")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CausedBy { get; init; }

    /// The schema's token usage, in the same JSON form as a payload.
    [JsonPropertyName("usage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Usage { get; init; }

    [JsonPropertyName("usage_is_echo")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UsageIsEcho { get; init; }

    [JsonPropertyName("cache_creation_tokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? CacheCreationTokens { get; init; }

    /// Never sent: without it, two sightings of one event with different counts look like one and its repeat.
    [JsonIgnore]
    public RepeatedUsage? RepeatedUsage { get; init; }

    /// Metadata keys the vendor's stored events carry beside the common ones, each a string, a number or a boolean.
    [JsonPropertyName("vendor_metadata")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonElement>? VendorMetadata { get; init; }

    [JsonPropertyName("attachments")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CanonicalBatchAttachment[]? Attachments { get; init; }

    /// On a user message event only. Format 1 reserves it, so a server that does not read stamps ignores it
    [JsonPropertyName("stamp")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CanonicalBatchStamp? Stamp { get; init; }

    public static CanonicalBatchEvent Of(CanonicalEvent e, int line, CanonicalBatchStamp? stamp = null) => new() {
        Type                = e.EventType,
        Payload             = Element(CanonicalEventJson.Write(e.Payload)),
        EventId             = e.EventId,
        Line                = line,
        Timestamp           = e.Timestamp,
        RecordTimestamp     = e.RecordTimestamp,
        CausedBy            = e.CausedBy,
        Usage               = e.Usage is { } usage ? Element(CanonicalEventJson.WriteUsage(usage)) : null,
        UsageIsEcho         = e.UsageIsEcho,
        CacheCreationTokens = e.CacheCreationTokens,
        RepeatedUsage       = e.RepeatedUsage is { } repeated ? new(Element(CanonicalEventJson.WriteUsage(repeated)), e.RepeatedCacheCreationTokens) : null,
        VendorMetadata      = Metadata(e),
        Attachments = e.Attachments is { Count: > 0 } attachments
            ? [.. attachments.Select(a => new CanonicalBatchAttachment(a.Id, a.MessageId, a.BlockIndex, a.FileName, a.ContentType, a.Data))]
            : null,
        Stamp = stamp,
    };

    static JsonElement Element(string json) {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// Both of the event's vendor maps in one; a key in both takes the typed value.
    static Dictionary<string, JsonElement>? Metadata(CanonicalEvent e) {
        Dictionary<string, JsonElement>? metadata = null;

        if (e.VendorMetadata is { } strings)
            foreach (var (key, value) in strings)
                (metadata ??= new(StringComparer.Ordinal))[key] = JsonSerializer.SerializeToElement(value, CapacitorJsonContext.Default.String);

        if (e.VendorMetadataValues is { } values)
            foreach (var (key, value) in values) {
                (metadata ??= new(StringComparer.Ordinal))[key] = value switch {
                    long number => JsonSerializer.SerializeToElement(number, CapacitorJsonContext.Default.Int64),
                    bool flag   => JsonSerializer.SerializeToElement(flag, CapacitorJsonContext.Default.Boolean),
                    _           => throw new ArgumentException($"Vendor metadata {key} is a {value.GetType().Name}, not a long or a bool", nameof(e)),
                };
            }

        return metadata;
    }
}
