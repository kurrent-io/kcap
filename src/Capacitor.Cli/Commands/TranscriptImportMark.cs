using System.Text.Json.Serialization;

namespace Capacitor.Cli.Commands;

/// <summary>
/// How far an import delivered a transcript: <see cref="Lines"/> complete lines read and accepted, after
/// which the server answered <see cref="Watermark"/> for its last line. The two differ when trailing lines
/// produce no event, which the server's watermark cannot see. <see cref="Finished"/> says a subagent's delivery
/// ended with its stop landing, which a mark taken at a checkpoint or before the stop does not.
/// </summary>
internal sealed record TranscriptImportMark(
    [property: JsonPropertyName("lines")]     int Lines,
    [property: JsonPropertyName("watermark")] int Watermark,
    [property: JsonPropertyName("prefix_sha256"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PrefixSha256 = null,
    [property: JsonPropertyName("finished"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Finished = false
);
