using System.Text.Json.Serialization;

namespace Capacitor.Models.Transcripts.ContextLog;

public sealed record LogCompactionSummary : LogItem {
    [JsonPropertyName("text")] public required string Text { get; init; }
}
