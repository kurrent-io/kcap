using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

/// A session on a work item the viewer can see: the part it sits in, or null when it sits on the work item itself.
public sealed record WorkItemSessionDto {
    [JsonPropertyName("session_id")]       public required string SessionId { get; init; }
    [JsonPropertyName("part_id")]          public string? PartId { get; init; }
    [JsonPropertyName("title")]            public string? Title { get; init; }
    [JsonPropertyName("vendor")]           public string? Vendor { get; init; }
    [JsonPropertyName("owner")]            public RepoSessionOwnerDto? Owner { get; init; }
    [JsonPropertyName("last_activity_at")] public DateTimeOffset? LastActivityAt { get; init; }
}
