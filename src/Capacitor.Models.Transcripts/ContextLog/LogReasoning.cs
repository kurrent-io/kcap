using System.Text.Json;
using System.Text.Json.Serialization;

namespace Capacitor.Models.Transcripts.ContextLog;

public sealed record LogReasoning : LogItem {
    [JsonPropertyName("vendor")] public required string Vendor { get; init; }
    [JsonPropertyName("model_family")] public required string ModelFamily { get; init; }
    [JsonPropertyName("summary")] public string? Summary { get; init; }
    /// The vendor's payload, verbatim.
    [JsonPropertyName("opaque")] public JsonElement? Opaque { get; init; }
}
