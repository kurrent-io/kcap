using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

public sealed record GroupChatMembershipDto {
    [JsonPropertyName("group_id")]            public required string GroupId { get; init; }
    /// A <see cref="GroupChatRoles"/> literal.
    [JsonPropertyName("role")]                public required string Role { get; init; }
    [JsonPropertyName("is_main")]             public bool IsMain { get; init; }
    [JsonPropertyName("participant_vendors")] public string[] ParticipantVendors { get; init; } = [];
    /// This session's participant left a group that is still open; false otherwise, and from a server that does not send it.
    [JsonPropertyName("left")]                public bool Left { get; init; }
}
