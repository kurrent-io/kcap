using System.Text.Json;
using System.Text.Json.Serialization;
using Capacitor.Models.Transcripts.Facts;

namespace Capacitor.Models.Transcripts.Harness.Codex;

public sealed class CodexHostedFactContext : FactContext {
    /// Every item seen, by turn and id, and whether it has ended. The app server reports an item again after a reconnect.
    internal BoundedMap<bool> Items { get; } = new(512);

    internal static string KeyOf(string turn, string item) => $"{turn}:{item}";

    /// True when items of more than one turn had this id, or may have had it.
    internal bool MayBeShared(string item) => Items.IsFull || Items.Entries.Count(e => e.Key.AsSpan(e.Key.IndexOf(':') + 1).SequenceEqual(item)) > 1;

    public override string Save() => JsonSerializer.Serialize(new CodexHostedFactState {
        Version = CodexHostedFactState.CurrentVersion, Items = Items.Save(),
    }, CodexHostedFactJsonContext.Default.CodexHostedFactState);

    internal static CodexHostedFactContext? Load(string saved) {
        if (JsonSerializer.Deserialize(saved, CodexHostedFactJsonContext.Default.CodexHostedFactState) is not { Version: CodexHostedFactState.CurrentVersion } state) return null;

        var context = new CodexHostedFactContext();
        context.Items.Load(state.Items);
        return context;
    }
}

/// <see cref="CodexHostedFactContext"/> as it is saved.
public sealed record CodexHostedFactState {
    public const int CurrentVersion = 1;

    public required int              Version { get; init; }
    public Dictionary<string, bool>? Items   { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CodexHostedFactState))]
sealed partial class CodexHostedFactJsonContext : JsonSerializerContext;
