using System.Text.Json;
using Kurrent.Agent.Schema.Events;
using static Capacitor.Models.Transcripts.ContinuationText;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// What a rollout carries between lines. The turn model, the usage cluster, the web-search pairing
/// and the patch stash span batches, because a cluster's `token_count`, a search's `web_search_end`
/// and a `patch_apply_end` can land in another flush than the events they belong to; the exec stash
/// and the index of results returned this batch are cleared at every batch boundary.
public sealed class CodexRolloutContext : TranscriptContext {
    /// An end is followed by its output on the next line, so only a crashed or truncated run, or an
    /// end that came after its output in a later batch, leaves more than a few waiting.
    const int MaxPendingPatches = 64;

    internal string? Model { get; set; }

    /// Every reasoning, assistant text, agent message and tool call since the last finalization.
    internal List<ClusterMember> Cluster { get; } = [];

    /// Set when a token_count produced usage; the next member then opens a new cluster.
    internal bool ClusterFinalized { get; set; }

    internal Queue<string> PendingWebSearchCallIds { get; } = new();

    /// Every id ever queued, so a re-delivered `web_search_end` cannot queue it twice and pair a
    /// later search with the wrong id.
    internal HashSet<string> EnqueuedWebSearchCallIds { get; } = new(StringComparer.Ordinal);

    /// The id each search line was given, so a re-delivered line gets the same one back after the
    /// queue has drained.
    internal Dictionary<Guid, string> AssignedWebSearchCallIds { get; } = [];

    internal Dictionary<string, CodexExecResultExtension>         PendingExec    { get; } = new(StringComparer.Ordinal);
    internal OrderedDictionary<string, CodexPatchResultExtension> PendingPatch   { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, Guid>                             EmittedResults { get; } = new(StringComparer.Ordinal);

    public override void BeginBatch() {
        PendingExec.Clear();
        EmittedResults.Clear();
    }

    /// Holds an end for its output still to come; past the bound the oldest waiting end is dropped.
    internal void StashPatch(string callId, CodexPatchResultExtension patch) {
        if (PendingPatch.Count >= MaxPendingPatches && !PendingPatch.ContainsKey(callId)) PendingPatch.RemoveAt(0);
        PendingPatch[callId] = patch;
    }

    internal void Track(CanonicalEvent evt) {
        if (Cluster.Exists(m => m.EventId == evt.EventId)) return;
        if (ClusterFinalized) {
            Cluster.Clear();
            ClusterFinalized = false;
        }
        var toolName = evt.Payload is AssistantToolCallsGenerated calls && calls.ToolCalls.Count > 0 ? calls.ToolCalls[0].ToolName : null;
        Cluster.Add(new(evt.EventId, evt.EventType, toolName));
    }

    public override int? StateVersion => 1;

    const string ModelKey            = "model";
    const string ClusterKey          = "cluster";
    const string ClusterFinalizedKey = "cluster_finalized";
    const string SearchesWaitingKey  = "searches_waiting";
    const string PatchOrderKey       = "patch_order";
    const string SearchSeen          = "search:";
    const string SearchLine          = "search_line:";
    const string Exec                = "exec:";
    const string Patch               = "patch:";
    const string Result              = "result:";

    public override void SaveState(IDictionary<string, string> state) {
        if (Model is { } model) state[ModelKey] = model;
        if (Cluster.Count > 0) state[ClusterKey] = JsonSerializer.Serialize([.. Cluster], CodexStateJsonContext.Default.ClusterMemberArray);
        if (ClusterFinalized) state[ClusterFinalizedKey] = "";
        if (PendingWebSearchCallIds.Count > 0) state[SearchesWaitingKey] = Strings(PendingWebSearchCallIds);
        if (PendingPatch.Count > 0) state[PatchOrderKey] = Strings(PendingPatch.Keys);

        foreach (var id in EnqueuedWebSearchCallIds) state[SearchSeen + id] = "";
        foreach (var (line, id) in AssignedWebSearchCallIds) state[$"{SearchLine}{line:N}"] = id;
        foreach (var (id, exec) in PendingExec) state[Exec + id] = JsonSerializer.Serialize(exec, CodexJsonContext.Default.CodexExecResultExtension);
        foreach (var (id, patch) in PendingPatch) state[Patch + id] = JsonSerializer.Serialize(patch, CodexJsonContext.Default.CodexPatchResultExtension);
        foreach (var (id, result) in EmittedResults) state[Result + id] = result.ToString("N");

        static string Strings(IEnumerable<string> values) => JsonSerializer.Serialize([.. values], CodexStateJsonContext.Default.StringArray);
    }

    public override void RestoreState(IReadOnlyDictionary<string, string> state) {
        // The order is only in the list, as the entries come back in any.
        if (state.TryGetValue(PatchOrderKey, out var order))
            foreach (var id in Value(order, CodexStateJsonContext.Default.StringArray)) {
                if (!state.TryGetValue(Patch + id, out var patch)) throw new FormatException("A saved patch is missing");
                PendingPatch[id] = Value(patch, CodexJsonContext.Default.CodexPatchResultExtension);
            }

        foreach (var (key, value) in state) {
            switch (key) {
                case ModelKey:            Model = value; continue;
                case ClusterKey:          Cluster.AddRange(Value(value, CodexStateJsonContext.Default.ClusterMemberArray)); continue;
                case ClusterFinalizedKey: ClusterFinalized = true; continue;
                case PatchOrderKey:       continue;
                case SearchesWaitingKey:
                    foreach (var id in Value(value, CodexStateJsonContext.Default.StringArray)) PendingWebSearchCallIds.Enqueue(id);
                    continue;
            }

            if (key.StartsWith(SearchLine, StringComparison.Ordinal)) AssignedWebSearchCallIds[Id(key[SearchLine.Length..])] = value;
            else if (key.StartsWith(SearchSeen, StringComparison.Ordinal)) EnqueuedWebSearchCallIds.Add(key[SearchSeen.Length..]);
            else if (key.StartsWith(Exec, StringComparison.Ordinal)) PendingExec[key[Exec.Length..]] = Value(value, CodexJsonContext.Default.CodexExecResultExtension);
            else if (key.StartsWith(Result, StringComparison.Ordinal)) EmittedResults[key[Result.Length..]] = Id(value);
            else if (!key.StartsWith(Patch, StringComparison.Ordinal) || !PendingPatch.ContainsKey(key[Patch.Length..])) throw Unknown(key);
        }
    }

    internal readonly record struct ClusterMember(Guid EventId, string EventType, string? ToolName);
}
