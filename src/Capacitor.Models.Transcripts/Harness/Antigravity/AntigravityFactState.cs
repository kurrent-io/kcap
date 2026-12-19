using System.Text.Json.Serialization;

namespace Capacitor.Models.Transcripts.Harness.Antigravity;

/// <see cref="AntigravityFactContext"/> as it is saved. <see cref="Version"/> goes up with any change a saved state
/// cannot be read across.
sealed record AntigravityFactState {
    public const int CurrentVersion = 1;

    public required int                             Version       { get; init; }
    public string?                                  LastCreatedAt { get; init; }
    public IReadOnlyList<AntigravityPendingCall>?   PendingCalls  { get; init; }
    public IReadOnlyList<long>?                     Boundaries    { get; init; }
    public IReadOnlyList<AntigravityHeldResult>?    Held          { get; init; }
    public Dictionary<string, AntigravityToolStep>? HeldSteps     { get; init; }
    public IReadOnlyList<string>?                   UsageRows     { get; init; }
    public Dictionary<string, string>?              RunningSteps  { get; init; }
    public IReadOnlyList<string>?                   Commands      { get; init; }
}

sealed record AntigravityPendingCall(string CallId, long Step, Guid Planner);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AntigravityFactState))]
sealed partial class AntigravityFactJsonContext : JsonSerializerContext;
