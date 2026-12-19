using System.Text.Json;
using Capacitor.Models.Transcripts.Facts;

namespace Capacitor.Models.Transcripts.Harness.Codex;

public sealed class CodexFactContext : FactContext {
    internal CodexRolloutContext Recording { get; } = new();

    /// The turn the source is in.
    internal string? Turn { get; set; }

    internal BoundedMap<CodexOpenCall> OpenCalls { get; } = new(512);

    /// Codex writes a call's structured outcome within a few lines of its output.
    internal BoundedMap<CodexAnswered> Results { get; } = new(256);

    /// Calls whose id stands for another one now, by <see cref="EarlierKey"/>.
    internal BoundedMap<CodexEarlierCall> Earlier { get; } = new(256);

    /// How calls that nothing here asked for ended, until their output comes.
    internal BoundedMap<CodexEvidence> Evidence { get; } = new(64);

    internal static string EarlierKey(string? turn, string callId) => $"{turn}/{callId}";

    public override string Save() => JsonSerializer.Serialize(new CodexFactState {
        Version          = CodexFactState.CurrentVersion,
        Model            = Recording.Model,
        Turn             = Turn,
        Cluster          = Recording.Cluster.Count > 0 ? [.. Recording.Cluster.Select(m => new CodexClusterState(m.EventId, m.EventType, m.ToolName))] : null,
        ClusterFinalized = Recording.ClusterFinalized ? true : null,
        PendingSearches  = Recording.PendingWebSearchCallIds.Count > 0 ? [.. Recording.PendingWebSearchCallIds] : null,
        AssignedSearches = Recording.AssignedWebSearchCallIds.Count > 0 ? Recording.AssignedWebSearchCallIds : null,
        OpenCalls        = OpenCalls.Save(),
        Results          = Results.Save(),
        Earlier          = Earlier.Save(),
        Evidence         = Evidence.Save(),
    }, CodexFactJsonContext.Default.CodexFactState);

    internal static CodexFactContext? Load(string saved) {
        if (JsonSerializer.Deserialize(saved, CodexFactJsonContext.Default.CodexFactState) is not { Version: CodexFactState.CurrentVersion } state) return null;

        var context   = new CodexFactContext { Turn = state.Turn };
        var recording = context.Recording;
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

        context.OpenCalls.Load(state.OpenCalls);
        context.Results.Load(state.Results);
        context.Earlier.Load(state.Earlier);
        context.Evidence.Load(state.Evidence);
        return context;
    }
}
