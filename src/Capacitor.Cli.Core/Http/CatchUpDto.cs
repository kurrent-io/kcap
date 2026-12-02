using System.Text.Json.Serialization;

namespace Capacitor.Cli.Core.Http;

/// <summary>The passes the caller received, in <see cref="Released"/>. Only a server that still gates passes behind
/// Share with my agent sends <see cref="Notices"/>: one fixed notice per pass not shared, carrying nothing anyone wrote.
/// <see cref="NextCursor"/> reads the older passes; a server that predates paging sends none.</summary>
public record CatchUpDto(
    [property: JsonPropertyName("notices")]     List<string>?         Notices,
    [property: JsonPropertyName("next_cursor")] string?               NextCursor,
    [property: JsonPropertyName("released")]    List<CatchUpPassDto>? Released);
