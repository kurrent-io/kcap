using System.Text.Json;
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
