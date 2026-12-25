using System.Text.Json.Serialization;

namespace Capacitor.Cli.Core.Http;

/// <param name="PublishedByDisplayName">Null when the publisher has no named account, and from a server that does not send it.</param>
public record ArtefactVersionDto(
    [property: JsonPropertyName("version")]                   int     Version,
    [property: JsonPropertyName("published_by_display_name")] string? PublishedByDisplayName,
    [property: JsonPropertyName("published_by")]              string? PublishedBy);
