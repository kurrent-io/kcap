using System.Text.Json;
using Capacitor.Models.Transcripts.Facts;

namespace Capacitor.Models.Transcripts.Harness.Codex;

public sealed class CodexFactContext : FactContext {
    internal CodexRolloutContext Recording { get; } = new();

    /// Codex never writes the same line twice, so a copy is one delivered again soon after the first.
    const int MaxLines = 256;

    /// The ids of the last lines read, each once and in the order they were last written.
    List<Guid> Lines { get; } = [];

    /// The turn the source is in.
    internal string? Turn { get; set; }

    /// By call id, while a request, an output or an ending with it waits for what goes with it. Unbounded: with one forgotten
    /// what comes later is of no call, and a later call with its id looks like the only one.
    internal OrderedDictionary<string, CodexCallHistory> Waiting { get; } = new(StringComparer.Ordinal);

    /// The other ones, the last used last, for a late ending: Codex writes it within a few lines of the output.
    internal BoundedMap<CodexCallHistory> Settled { get; } = new(256);

    /// False for a line that was read already. One written twice is one record, so a copy must change nothing kept here.
    /// <param name="callId">The call it names. While that is kept, a copy is known however late it comes.</param>
    internal bool Reads(Guid line, string? callId) {
        var isCopy = Lines.Remove(line);
        if (Lines.Count == MaxLines) Lines.RemoveAt(0);
        Lines.Add(line);
        return !isCopy && (callId is null || Find(callId)?.Has(line) != true);
    }

    CodexCallHistory? Find(string callId) => Waiting.GetValueOrDefault(callId) ?? Settled[callId];

    internal CodexCallHistory History(string callId) => Find(callId) ?? new();

    /// Puts back what <see cref="History"/> gave out, where it belongs now.
    internal void Keep(string callId, CodexCallHistory history) {
        history.Trim();
        Settled.Remove(callId);
        if (history.Waits) {
            Waiting[callId] = history;
        } else {
            Waiting.Remove(callId);
            Settled.Set(callId, history);
        }
    }

    public override string Save() => JsonSerializer.Serialize(new CodexFactState {
        Version          = CodexFactState.CurrentVersion,
        Lines            = Lines.Count > 0 ? [.. Lines] : null,
        Model            = Recording.Model,
        Turn             = Turn,
        Cluster          = Recording.Cluster.Count > 0 ? [.. Recording.Cluster.Select(m => new CodexClusterState(m.EventId, m.EventType, m.ToolName))] : null,
        ClusterFinalized = Recording.ClusterFinalized ? true : null,
        PendingSearches  = Recording.PendingWebSearchCallIds.Count > 0 ? [.. Recording.PendingWebSearchCallIds] : null,
        AssignedSearches = Recording.AssignedWebSearchCallIds.Count > 0 ? Recording.AssignedWebSearchCallIds : null,
        Waiting          = Waiting.Count > 0 ? new(Waiting) : null,
        Settled          = Settled.Save(),
    }, CodexFactJsonContext.Default.CodexFactState);

    internal static CodexFactContext? Load(string saved) {
        if (JsonSerializer.Deserialize(saved, CodexFactJsonContext.Default.CodexFactState) is not { Version: CodexFactState.CurrentVersion } state) return null;

        var context   = new CodexFactContext { Turn = state.Turn };
        var recording = context.Recording;
        context.Lines.AddRange(state.Lines ?? []);
        recording.Model            = state.Model;
        recording.ClusterFinalized = state.ClusterFinalized == true;
        foreach (var member in state.Cluster ?? []) recording.Cluster.Add(new(member.EventId, member.EventType, member.ToolName));
        foreach (var id in state.PendingSearches ?? []) {
            recording.PendingWebSearchCallIds.Enqueue(id);
            recording.EnqueuedWebSearchCallIds.Add(id);
        }
        foreach (var (line, id) in state.AssignedSearches ?? []) {
            recording.AssignedWebSearchCallIds[line] = id;
            recording.EnqueuedWebSearchCallIds.Add(id);
        }

        foreach (var (id, history) in state.Waiting ?? []) context.Waiting[id] = history;
        context.Settled.Load(state.Settled);
        return context;
    }
}
