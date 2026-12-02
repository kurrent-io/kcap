using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

/// <see cref="State"/> is a participant state, or <see cref="GroupChatStates.Failed"/> when its join failed.
public sealed record GroupChatParticipantDto {
    [JsonPropertyName("participant_id")]      public required string ParticipantId { get; init; }
    [JsonPropertyName("vendor")]              public required string Vendor { get; init; }
    /// The name the group gives the participant ("Claude 2"); null from a server that does not send it.
    [JsonPropertyName("display")]             public string? Display { get; init; }
    [JsonPropertyName("model")]               public required string Model { get; init; }
    /// The reasoning effort it runs at; null when unknown or from a server that does not send it.
    [JsonPropertyName("effort")]              public string? Effort { get; init; }
    [JsonPropertyName("is_host")]             public bool IsHost { get; init; }
    [JsonPropertyName("is_main")]             public bool IsMain { get; init; }
    [JsonPropertyName("state")]               public required string State { get; init; }
    [JsonPropertyName("agent_id")]            public string? AgentId { get; init; }
    [JsonPropertyName("session_id")]          public string? SessionId { get; init; }
    [JsonPropertyName("earlier_session_ids")] public string[] EarlierSessionIds { get; init; } = [];
    /// The session holding the guest's hidden introduction; null when the guest was never introduced or that session was deleted.
    [JsonPropertyName("introduced_session_id")] public string? IntroducedSessionId { get; init; }
    /// The event number of <see cref="IntroducedSessionId"/> through which the introduction and its acknowledgement run;
    /// null while the server has not bounded it, which hides that whole session.
    [JsonPropertyName("introduced_through")]    public long? IntroducedThrough { get; init; }
}
