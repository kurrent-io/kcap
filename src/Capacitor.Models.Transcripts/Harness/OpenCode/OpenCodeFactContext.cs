using System.Text.Json;
using System.Text.Json.Serialization;
using Capacitor.Models.Transcripts.Facts;

namespace Capacitor.Models.Transcripts.Harness.OpenCode;

public sealed class OpenCodeFactContext : FactContext {
    /// OpenCode sends a message again only while its turn runs.
    internal BoundedMap<OpenCodeSentMessage> Messages { get; } = new(32);

    public override string Save() => JsonSerializer.Serialize(new OpenCodeFactState {
        Version = OpenCodeFactState.CurrentVersion, Messages = Messages.Save(),
    }, OpenCodeFactJsonContext.Default.OpenCodeFactState);

    internal static OpenCodeFactContext? Load(string saved) {
        if (JsonSerializer.Deserialize(saved, OpenCodeFactJsonContext.Default.OpenCodeFactState) is not { Version: OpenCodeFactState.CurrentVersion } state) return null;

        var context = new OpenCodeFactContext();
        context.Messages.Load(state.Messages);
        return context;
    }
}

/// <see cref="OpenCodeFactContext"/> as it is saved.
public sealed record OpenCodeFactState {
    public const int CurrentVersion = 1;

    public required int                             Version  { get; init; }
    public Dictionary<string, OpenCodeSentMessage>? Messages { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(OpenCodeFactState))]
sealed partial class OpenCodeFactJsonContext : JsonSerializerContext;
