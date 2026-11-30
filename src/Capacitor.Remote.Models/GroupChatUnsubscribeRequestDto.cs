using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

public sealed record GroupChatUnsubscribeRequestDto {
    [JsonPropertyName("group_id")] public required string GroupId { get; init; }
}
