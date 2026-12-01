using System.Text.Json.Serialization;

namespace Capacitor.Remote.Models;

/// <summary>One type's switches; the server replaces them. A null <see cref="AppEnabled"/> keeps the stored one.</summary>
public sealed record NotificationPrefUpdateRequestDto(
    [property: JsonPropertyName("enabled")]       bool  Enabled,
    [property: JsonPropertyName("app_enabled")]   bool? AppEnabled,
    [property: JsonPropertyName("slack_enabled")] bool  SlackEnabled);
