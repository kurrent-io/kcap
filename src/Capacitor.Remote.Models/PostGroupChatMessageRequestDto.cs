using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

public sealed record PostGroupChatMessageRequestDto {
    [JsonPropertyName("message_id")]     public Guid? MessageId { get; init; }
    [JsonPropertyName("text")]           public string? Text { get; init; }
    [JsonPropertyName("attachment_ids")] public string[]? AttachmentIds { get; init; }
}
