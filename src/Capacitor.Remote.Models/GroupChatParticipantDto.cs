using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

public sealed record GroupChatParticipantDto {
    [JsonPropertyName("participant_id")]      public required string ParticipantId { get; init; }
    [JsonPropertyName("vendor")]              public required string Vendor { get; init; }
    [JsonPropertyName("model")]               public required string Model { get; init; }
    [JsonPropertyName("is_host")]             public bool IsHost { get; init; }
    [JsonPropertyName("is_main")]             public bool IsMain { get; init; }
    [JsonPropertyName("state")]               public required string State { get; init; }
    [JsonPropertyName("agent_id")]            public string? AgentId { get; init; }
    [JsonPropertyName("session_id")]          public string? SessionId { get; init; }
    [JsonPropertyName("earlier_session_ids")] public string[] EarlierSessionIds { get; init; } = [];
    /// The last event number of <see cref="SessionId"/> that belongs to the guest's hidden introduction; null when none.
    [JsonPropertyName("introduced_through")]  public long? IntroducedThrough { get; init; }
}
