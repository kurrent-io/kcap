using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

public sealed record GroupChatEntryPageDto {
    [JsonPropertyName("entries")]     public required GroupChatEntryDto[] Entries { get; init; }
    [JsonPropertyName("next_cursor")] public string? NextCursor { get; init; }
}
