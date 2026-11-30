using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

/// <summary>The item a notification is about. Kind is session, work_item, page or hosted_agent; an unknown kind shows like any other.</summary>
public sealed record NotificationSubjectDto {
    [JsonPropertyName("kind")]     public string  Kind     { get; init; } = "";
    [JsonPropertyName("title")]    public string  Title    { get; init; } = "";
    [JsonPropertyName("summary")]  public string? Summary  { get; init; }
    [JsonPropertyName("url")]      public string? Url      { get; init; }
    [JsonPropertyName("external")] public bool    External { get; init; }
}
