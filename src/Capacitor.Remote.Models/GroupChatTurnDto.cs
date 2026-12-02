using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

public sealed record GroupChatTurnDto {
    [JsonPropertyName("turn_id")]        public required Guid TurnId { get; init; }
    [JsonPropertyName("participant_id")] public required string ParticipantId { get; init; }
    [JsonPropertyName("kind")]           public required string Kind { get; init; }
    [JsonPropertyName("message_id")]     public required Guid MessageId { get; init; }
    /// A failure code when failed, an unclear reason when unclear, the gate's reason when refused, a <see cref="GroupChatTurnWaitReasons"/>
    /// literal when waiting past 20 s, else null.
    [JsonPropertyName("state")]          public required string State { get; init; }
    [JsonPropertyName("reason")]         public string? Reason { get; init; }
    [JsonPropertyName("requested_at")]   public required DateTimeOffset RequestedAt { get; init; }
    /// A <see cref="GroupChatTurnBlockers"/> literal while a running turn waits on the user; null otherwise and from older servers.
    [JsonPropertyName("blocked_on")]     public string? BlockedOn { get; init; }
}
