using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

public sealed record GroupChatWriteResponseDto {
    [JsonPropertyName("group_id")]       public required string GroupId { get; init; }
    [JsonPropertyName("participant_id")] public string? ParticipantId { get; init; }
    [JsonPropertyName("message_id")]     public Guid? MessageId { get; init; }
    [JsonPropertyName("turn_id")]        public Guid? TurnId { get; init; }
    [JsonPropertyName("steered")]        public bool Steered { get; init; }
}
