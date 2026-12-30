using System.Text.Json.Serialization;
using Capacitor.Cli.Core.History;

namespace Capacitor.Cli.Sqlite.History;

/// <summary>One row of a source's private stream: where it continues, and what changed in its state, or all of it in a
/// snapshot.</summary>
/// <param name="Digest">Of the whole state after this row, so a lost or damaged row is noticed rather than read on from.</param>
sealed record SourceRow(
        [property: JsonPropertyName("generation")] int Generation,
        [property: JsonPropertyName("cursor")] SourceCursor Cursor,
        [property: JsonPropertyName("position")] int Position,
        [property: JsonPropertyName("state_version")] int StateVersion,
        [property: JsonPropertyName("digest")] string Digest,
        [property: JsonPropertyName("set"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? Set,
        [property: JsonPropertyName("removed"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? Removed
    ) {
    public const string Opened   = "Opened";
    public const string Advanced = "Advanced";
    public const string Snapshot = "Snapshot";
}
