using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

public sealed record MakeGroupChatMainRequestDto {
    [JsonPropertyName("participant_id")] public string? ParticipantId { get; init; }
}
