using System.Text.Json;
using System.Text.Json.Serialization;
using Capacitor.Models.Transcripts.Facts;

namespace Capacitor.Models.Transcripts.Harness.Kiro;

public sealed class KiroFactContext(string sessionId, string idScope) : FactContext {
    internal KiroContext Recording { get; } = new(sessionId, idScope);

    /// What each call and result said, hashed, by the id of its event: KAS writes a call again as it is approved.
    internal BoundedMap<Guid> Seen { get; } = new(512);

    public override string Save() => JsonSerializer.Serialize(new KiroFactState {
        Version = KiroFactState.CurrentVersion, LastPromptAt = Recording.LastPromptAt, Seen = Seen.Save(),
    }, KiroFactJsonContext.Default.KiroFactState);

    internal static KiroFactContext? Load(string sessionId, string idScope, string saved) {
        if (JsonSerializer.Deserialize(saved, KiroFactJsonContext.Default.KiroFactState) is not { Version: KiroFactState.CurrentVersion } state) return null;

        var context = new KiroFactContext(sessionId, idScope);
        context.Recording.LastPromptAt = state.LastPromptAt;
        context.Seen.Load(state.Seen);
        return context;
    }
}

/// <see cref="KiroFactContext"/> as it is saved.
public sealed record KiroFactState {
    public const int CurrentVersion = 1;

    public required int              Version      { get; init; }
    public DateTimeOffset?           LastPromptAt { get; init; }
    public Dictionary<string, Guid>? Seen         { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(KiroFactState))]
sealed partial class KiroFactJsonContext : JsonSerializerContext;
