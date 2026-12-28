using System.Text.Json;
using System.Text.Json.Serialization;
using Capacitor.Cli.Core.Transcripts;

namespace Capacitor.Cli.Sqlite.History;

/// <summary>What is stored beside an event's payload. The row's own id is scoped to the source, so the canonical id is
/// kept here.</summary>
sealed record HistoryEnvelope {
    /// <summary>The major version of the agent schema the payload follows.</summary>
    [JsonPropertyName("schema")]
    public required int Schema { get; init; }

    [JsonPropertyName("vendor")]
    public required string Vendor { get; init; }

    [JsonPropertyName("source")]
    public required string Source { get; init; }

    [JsonPropertyName("event_id")]
    public required Guid EventId { get; init; }

    [JsonPropertyName("line")]
    public required int Line { get; init; }

    [JsonPropertyName("timestamp")]
    public required DateTimeOffset Timestamp { get; init; }

    [JsonPropertyName("record_timestamp"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecordTimestamp { get; init; }

    [JsonPropertyName("caused_by"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CausedBy { get; init; }

    [JsonPropertyName("usage"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Usage { get; init; }

    [JsonPropertyName("usage_is_echo"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UsageIsEcho { get; init; }

    [JsonPropertyName("cache_creation_tokens"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? CacheCreationTokens { get; init; }

    [JsonPropertyName("repeated_usage"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RepeatedUsage? RepeatedUsage { get; init; }

    [JsonPropertyName("vendor_metadata"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonElement>? VendorMetadata { get; init; }

    [JsonPropertyName("stamp"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CanonicalBatchStamp? Stamp { get; init; }

    /// <summary>The attachments' ids; their content is in the session's attachment stream.</summary>
    [JsonPropertyName("attachments"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid[]? Attachments { get; init; }
}
