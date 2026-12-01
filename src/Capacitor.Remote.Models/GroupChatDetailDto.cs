using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

public sealed record GroupChatDetailDto {
    [JsonPropertyName("group_id")]                 public required string GroupId { get; init; }
    /// Null, with the cutoff, once the host session is deleted.
    [JsonPropertyName("host_session_id")]          public string? HostSessionId { get; init; }
    [JsonPropertyName("host_cutoff_event_number")] public long? HostCutoffEventNumber { get; init; }
    /// A <see cref="GroupChatStates"/> literal: open or closed.
    [JsonPropertyName("state")]                    public required string State { get; init; }
    [JsonPropertyName("main_participant_id")]      public required string MainParticipantId { get; init; }
    [JsonPropertyName("daemon_name")]              public required string DaemonName { get; init; }
    [JsonPropertyName("participants")]             public required GroupChatParticipantDto[] Participants { get; init; }
    [JsonPropertyName("turns")]                    public required GroupChatTurnDto[] Turns { get; init; }
    [JsonPropertyName("created_at")]               public required DateTimeOffset CreatedAt { get; init; }
    [JsonPropertyName("closed_at")]                public DateTimeOffset? ClosedAt { get; init; }
}
