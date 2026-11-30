using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

public sealed record GroupChatEntryAuthorDto {
    /// user, agent or system.
    [JsonPropertyName("kind")]    public required string Kind { get; init; }
    [JsonPropertyName("id")]      public required string Id { get; init; }
    [JsonPropertyName("display")] public required string Display { get; init; }
    [JsonPropertyName("vendor")]  public string? Vendor { get; init; }
}
