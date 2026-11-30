using System.Text.Json.Serialization;

namespace Capacitor.Models.Transcripts.ContextLog;

/// A vendor-neutral row of a shared conversation's log. Concrete: an unknown kind reads as this type and consumers skip it.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind", IgnoreUnrecognizedTypeDiscriminators = true)]
[JsonDerivedType(typeof(LogUserMessage), LogItemKinds.UserMessage)]
[JsonDerivedType(typeof(LogAgentMessage), LogItemKinds.AgentMessage)]
[JsonDerivedType(typeof(LogToolInteraction), LogItemKinds.ToolInteraction)]
[JsonDerivedType(typeof(LogReasoning), LogItemKinds.Reasoning)]
[JsonDerivedType(typeof(LogCompactionSummary), LogItemKinds.CompactionSummary)]
[JsonDerivedType(typeof(LogNote), LogItemKinds.Note)]
public record LogItem {
    /// KurrentDB commit position.
    [JsonPropertyName("position")] public required ulong Position { get; init; }
    [JsonPropertyName("stream")] public required string Stream { get; init; }
    [JsonPropertyName("event_number")] public required long EventNumber { get; init; }
    [JsonPropertyName("at")] public required DateTimeOffset At { get; init; }
    [JsonPropertyName("author")] public required LogAuthor Author { get; init; }
}
