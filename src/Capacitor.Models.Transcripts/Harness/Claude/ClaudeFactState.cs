using System.Text.Json.Serialization;

namespace Capacitor.Models.Transcripts.Harness.Claude;

/// <see cref="ClaudeFactContext"/> as it is saved. <see cref="Version"/> goes up with any change a saved state cannot
/// be read across.
public sealed record ClaudeFactState {
    public const int CurrentVersion = 1;

    public required int                  Version          { get; init; }
    public Guid?                         OpenPrompt       { get; init; }
    public string?                       OpenPromptParent { get; init; }
    public IReadOnlyList<string>?        OpenLine         { get; init; }
    public IReadOnlyList<Guid>?          Answered         { get; init; }
    public Dictionary<Guid, Guid>?       Retractions      { get; init; }
    public Dictionary<string, string>?   OpenCalls        { get; init; }
    public ClaudeOpenResponse?           Response         { get; init; }
    public IReadOnlyList<string>?        ChargedResponses { get; init; }
    public Dictionary<string, string>?   SettledResults   { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ClaudeFactState))]
sealed partial class ClaudeFactJsonContext : JsonSerializerContext;
