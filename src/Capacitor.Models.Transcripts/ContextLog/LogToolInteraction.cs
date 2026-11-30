using System.Text.Json;
using System.Text.Json.Serialization;

namespace Capacitor.Models.Transcripts.ContextLog;

public sealed record LogToolInteraction : LogItem {
    [JsonPropertyName("call_id")] public required string CallId { get; init; }
    [JsonPropertyName("tool_name")] public required string ToolName { get; init; }
    /// An <see cref="AcpToolKind"/> token, or null.
    [JsonPropertyName("tool_kind")] public string? ToolKind { get; init; }
    [JsonPropertyName("input")] public JsonElement? Input { get; init; }
    [JsonPropertyName("result")] public string? Result { get; init; }
    [JsonPropertyName("is_error")] public bool IsError { get; init; }
    [JsonPropertyName("changed_paths")] public string[]? ChangedPaths { get; init; }
}
