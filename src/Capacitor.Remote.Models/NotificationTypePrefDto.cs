using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

/// <summary>One notification type's switches: <see cref="Enabled"/> for the web bell, <see cref="AppEnabled"/> for the
/// desktop app's bell, and Slack. A type that is not Slack-capable is in-app only. A server that predates the app's own
/// switch sends no <c>app_enabled</c>.</summary>
public sealed record NotificationTypePrefDto {
    [JsonPropertyName("type")]          public string Type         { get; init; } = "";
    [JsonPropertyName("display_name")]  public string DisplayName  { get; init; } = "";
    [JsonPropertyName("description")]   public string Description  { get; init; } = "";
    [JsonPropertyName("enabled")]       public bool   Enabled      { get; init; }
    [JsonPropertyName("app_enabled")]   public bool?  AppEnabled   { get; init; }
    [JsonPropertyName("slack_enabled")] public bool   SlackEnabled { get; init; }
    [JsonPropertyName("slack_capable")] public bool   SlackCapable { get; init; } = true;
    [JsonPropertyName("retired")]       public bool   Retired      { get; init; }
}
