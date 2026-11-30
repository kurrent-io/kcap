using System.Text.Json.Serialization;

namespace Capacitor.Models.Transcripts.ContextLog;

/// <param name="Kind">A <see cref="LogAuthorKinds"/> token.</param>
/// <param name="Id">The user id, participant id or agent id.</param>
public sealed record LogAuthor(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("display")] string Display,
    [property: JsonPropertyName("vendor")] string? Vendor = null,
    [property: JsonPropertyName("model")] string? Model = null);
