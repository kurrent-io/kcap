using System.Text.Json.Serialization;

namespace Capacitor.Cli.Core.Files;

/// <param name="Paths">At most <see cref="FileSearch.MaxResults"/>, best first; a folder's ends in <c>/</c>.</param>
/// <param name="Refusal">Why nothing was searched, one of <see cref="FileSearchRefusals"/>.</param>
public sealed record FileSearchResult(
    [property: JsonPropertyName("paths")]   string[] Paths,
    [property: JsonPropertyName("refusal"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Refusal) {
    public bool Equals(FileSearchResult? other) => other is not null && Paths.SequenceEqual(other.Paths) && Refusal == other.Refusal;

    public override int GetHashCode() => HashCode.Combine(Paths.Length, Refusal);
}
