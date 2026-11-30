using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

public sealed record GroupChatRefusalDto {
    [JsonPropertyName("code")]   public required string Code { get; init; }
    [JsonPropertyName("reason")] public required string Reason { get; init; }
}
