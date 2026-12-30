using System.Text.Json.Serialization;

namespace Capacitor.Cli.Core.History;

/// <summary>The first line of an append-only source that history does not hold, with fingerprints of the bytes before it,
/// so a resume can seek there and still notice a source that was replaced or rewritten.</summary>
/// <param name="HeadLength">How many of the file's first bytes <paramref name="HeadHash"/> covers.</param>
/// <param name="TailLength">How many bytes just before <paramref name="Offset"/> <paramref name="TailHash"/> covers.</param>
/// <param name="Unterminated">The line before the cursor was read without its newline, which the file may gain later.</param>
public sealed record SourceCursor(
        [property: JsonPropertyName("line")] int NextLine,
        [property: JsonPropertyName("offset")] long Offset,
        [property: JsonPropertyName("head_length")] int HeadLength = 0,
        [property: JsonPropertyName("head")] string? HeadHash = null,
        [property: JsonPropertyName("tail_length")] int TailLength = 0,
        [property: JsonPropertyName("tail")] string? TailHash = null,
        [property: JsonPropertyName("unterminated"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Unterminated = false
    ) {
    public static readonly SourceCursor Start = new(0, 0);
}
