using System.Text.Json.Serialization;

namespace Capacitor.Cli.Sqlite.History;

/// <summary>A dispatch credited to a line. The row's id is the dispatch's, so a session cannot hold two.</summary>
sealed record DispatchRow([property: JsonPropertyName("source")] string Source, [property: JsonPropertyName("line")] int Line) {
    public const string Type = "DispatchConsumed";
}
