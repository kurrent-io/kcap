using System.Text.Json.Serialization;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// <see cref="CodexFactContext"/> as it is saved. <see cref="Version"/> goes up with any change a saved state cannot be
/// read across.
public sealed record CodexFactState {
    public const int CurrentVersion = 1;

    public required int                          Version          { get; init; }
    public IReadOnlyList<Guid>?                  Lines            { get; init; }
    public string?                               Model            { get; init; }
    public string?                               Turn             { get; init; }
    public IReadOnlyList<CodexClusterState>?     Cluster          { get; init; }
    public bool?                                 ClusterFinalized { get; init; }
    public IReadOnlyList<string>?                PendingSearches  { get; init; }
    public Dictionary<Guid, string>?             AssignedSearches { get; init; }
    public Dictionary<string, CodexCallHistory>? Open             { get; init; }
    public Dictionary<string, CodexCallHistory>? Settled          { get; init; }
}

public sealed record CodexClusterState(Guid EventId, string EventType, string? ToolName);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CodexFactState))]
sealed partial class CodexFactJsonContext : JsonSerializerContext;
