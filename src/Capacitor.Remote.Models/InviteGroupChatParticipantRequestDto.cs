using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

public sealed record InviteGroupChatParticipantRequestDto {
    [JsonPropertyName("request_id")] public Guid? RequestId { get; init; }
    [JsonPropertyName("vendor")]     public string? Vendor { get; init; }
    [JsonPropertyName("model")]      public string? Model { get; init; }
    [JsonPropertyName("effort")]     public string? Effort { get; init; }
    [JsonPropertyName("account_id")] public string? AccountId { get; init; }
}
