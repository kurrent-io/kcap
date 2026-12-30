using System.Text.Json;
using Capacitor.Models.Transcripts.Facts;

namespace Capacitor.Models.Transcripts.Harness.Codex;

public sealed class CodexHostedFactContext : FactContext {
    /// Every item that has started and not ended, by turn and id, however many: its call is given only when it starts.
    internal HashSet<string> Open { get; } = new(StringComparer.Ordinal);

    /// The items that have ended. The app server reports an item again after a reconnect.
    internal BoundedMap<bool> Ended { get; } = new(512);

    internal static string KeyOf(string turn, string item) => $"{turn}:{item}";

    /// True when items of more than one turn had this id, or may have had it.
    internal bool MayBeShared(string item) => Ended.IsFull || Open.Concat(Ended.Entries.Select(e => e.Key)).Count(k => k.AsSpan(k.IndexOf(':') + 1).SequenceEqual(item)) > 1;

    public override string Save() => JsonSerializer.Serialize(new CodexHostedFactState {
        Version = CodexHostedFactState.CurrentVersion,
        Items   = Ended.Entries.Concat(Open.Select(k => KeyValuePair.Create(k, false))).ToDictionary(StringComparer.Ordinal) is { Count: > 0 } items ? items : null,
    }, CodexHostedFactJsonContext.Default.CodexHostedFactState);

    internal static CodexHostedFactContext? Load(string saved) {
        if (JsonSerializer.Deserialize(saved, CodexHostedFactJsonContext.Default.CodexHostedFactState) is not { Version: CodexHostedFactState.CurrentVersion } state) return null;

        var context = new CodexHostedFactContext();
        foreach (var (key, ended) in state.Items ?? []) {
            if (ended) context.Ended.Set(key, true);
            else context.Open.Add(key);
        }

        return context;
    }
}
