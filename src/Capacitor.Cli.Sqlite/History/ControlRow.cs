using System.Text.Json.Serialization;

namespace Capacitor.Cli.Sqlite.History;

/// <summary>One row of a session's control stream, which every commit adds to: comparing its version is what makes a
/// commit that adds no event lose to a disable. The last row alone says what the session's recording is.</summary>
/// <param name="FromLine">With <paramref name="ToLine"/> and <paramref name="Position"/>, the input range the commit covered.</param>
sealed record ControlRow(
        [property: JsonPropertyName("recording")] Guid Recording,
        [property: JsonPropertyName("source")] string Source,
        [property: JsonPropertyName("generation")] int Generation,
        [property: JsonPropertyName("from")] int FromLine,
        [property: JsonPropertyName("to")] int ToLine,
        [property: JsonPropertyName("position")] int Position
    ) {
    public const string Opened    = "Opened";
    public const string Committed = "Committed";

    /// <summary>The session's history was deleted and must not come back. It is the only row left of it.</summary>
    public const string Disabled = "Disabled";
}
