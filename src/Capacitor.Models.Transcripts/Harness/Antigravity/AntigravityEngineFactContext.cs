using System.Text.Json;
using System.Text.Json.Serialization;
using Capacitor.Models.Transcripts.Facts;

namespace Capacitor.Models.Transcripts.Harness.Antigravity;

public sealed class AntigravityEngineFactContext : FactContext {
    /// Every step below this is projected, or was there when the conversation was reopened.
    internal long SettledBelow { get; private set; }

    /// Steps past <see cref="SettledBelow"/> that ended before one in front of them did.
    internal SortedSet<long> Settled { get; } = [];

    internal bool IsSettled(long step) => step < SettledBelow || Settled.Contains(step);

    internal void Settle(long step) {
        Settled.Add(step);
        Advance();
    }

    internal void SettleBelow(long step) {
        SettledBelow = Math.Max(SettledBelow, step);
        Settled.RemoveWhere(s => s < SettledBelow);
        Advance();
    }

    void Advance() {
        while (Settled.Remove(SettledBelow)) SettledBelow++;
    }

    public override string Save() => JsonSerializer.Serialize(new AntigravityEngineFactState {
        Version = AntigravityEngineFactState.CurrentVersion, SettledBelow = SettledBelow, Settled = Settled.Count > 0 ? [.. Settled] : null,
    }, AntigravityEngineFactJsonContext.Default.AntigravityEngineFactState);

    internal static AntigravityEngineFactContext? Load(string saved) {
        if (JsonSerializer.Deserialize(saved, AntigravityEngineFactJsonContext.Default.AntigravityEngineFactState) is not { Version: AntigravityEngineFactState.CurrentVersion } state) return null;

        var context = new AntigravityEngineFactContext { SettledBelow = state.SettledBelow };
        context.Settled.UnionWith(state.Settled ?? []);
        return context;
    }
}

/// <see cref="AntigravityEngineFactContext"/> as it is saved.
public sealed record AntigravityEngineFactState {
    public const int CurrentVersion = 1;

    public required int         Version      { get; init; }
    public long                 SettledBelow { get; init; }
    public IReadOnlyList<long>? Settled      { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AntigravityEngineFactState))]
sealed partial class AntigravityEngineFactJsonContext : JsonSerializerContext;
