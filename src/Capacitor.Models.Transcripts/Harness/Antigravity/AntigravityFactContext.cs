using System.Text.Json;
using Capacitor.Models.Transcripts.Facts;

namespace Capacitor.Models.Transcripts.Harness.Antigravity;

public sealed class AntigravityFactContext(string idScope) : FactContext {
    /// How many planner and prompt steps back a planner may be that was written after them.
    const int MaxBoundaries = 64;

    internal AntigravityContext Recording { get; } = new(idScope);

    /// The usage rows charged so far. The recorder writes a row again when its tokens are corrected, and a fact is not.
    internal BoundedMap<bool> UsageRows { get; } = new(512);

    /// The step of each result waiting for its call, by its event id.
    internal Dictionary<Guid, AntigravityToolStep> HeldSteps { get; } = [];

    /// The calls not answered yet that run a command.
    internal HashSet<string> Commands { get; } = new(StringComparer.Ordinal);

    /// The call each step still running answers, by its place in the conversation. A step whose call is forgotten would end
    /// another one.
    internal Dictionary<string, string> RunningSteps { get; } = new(StringComparer.Ordinal);

    /// Drops what no later step can ask for, and what the recording projection keeps only for a line delivered twice, which
    /// a fact source does not do.
    internal void Trim() {
        Recording.Claimed.Clear();
        Recording.PairedCallIds.Clear();
        Recording.UsageTimes.Clear();
        Recording.HeldResultIds.IntersectWith(Recording.Held.Select(h => h.EventId));
        Recording.QueuedCallIds.IntersectWith(Recording.PendingCallIds);
        foreach (var answered in Recording.CallSteps.Keys.Except(Recording.PendingCallIds).ToList()) {
            Recording.CallSteps.Remove(answered);
            Recording.CallPlanners.Remove(answered);
        }

        foreach (var claimed in HeldSteps.Keys.Except(Recording.HeldResultIds).ToList()) HeldSteps.Remove(claimed);
        Commands.IntersectWith(Recording.PendingCallIds.Concat(RunningSteps.Values));
        TrimBoundaries(Recording.BoundarySteps);
    }

    /// The first one after a waiting call and the last one before a held result say which of the two can belong together, so
    /// those stay however old they are.
    void TrimBoundaries(SortedSet<long> steps) {
        if (steps.Count <= MaxBoundaries) return;

        var kept = steps.Reverse().Take(MaxBoundaries).ToHashSet();
        foreach (var call in Recording.PendingCallIds.Select(id => Recording.CallSteps[id]).Where(s => s < long.MaxValue)) kept.Add(steps.GetViewBetween(call + 1, long.MaxValue).Min);
        foreach (var held in Recording.Held.Where(h => h.Step > long.MinValue)) kept.Add(steps.GetViewBetween(long.MinValue, held.Step - 1).Max);
        steps.IntersectWith(kept);
    }

    public override string Save() => JsonSerializer.Serialize(new AntigravityFactState {
        Version       = AntigravityFactState.CurrentVersion,
        LastCreatedAt = Recording.LastCreatedAt,
        PendingCalls  = Recording.PendingCallIds.Count > 0
            ? [.. Recording.PendingCallIds.Select(id => new AntigravityPendingCall(id, Recording.CallSteps[id], Recording.CallPlanners[id]))]
            : null,
        Boundaries    = Recording.BoundarySteps.Count > 0 ? [.. Recording.BoundarySteps] : null,
        Held          = Recording.Held.Count > 0 ? Recording.Held : null,
        UsageRows     = UsageRows.Save()?.Keys.ToList(),
        HeldSteps     = HeldSteps.Count > 0 ? HeldSteps : null,
        Commands      = Commands.Count > 0 ? [.. Commands] : null,
        RunningSteps  = RunningSteps.Count > 0 ? RunningSteps : null,
    }, AntigravityFactJsonContext.Default.AntigravityFactState);

    internal static AntigravityFactContext? Load(string idScope, string saved) {
        if (JsonSerializer.Deserialize(saved, AntigravityFactJsonContext.Default.AntigravityFactState) is not { Version: AntigravityFactState.CurrentVersion } state) return null;

        var context   = new AntigravityFactContext(idScope);
        var recording = context.Recording;
        recording.LastCreatedAt = state.LastCreatedAt;
        foreach (var call in state.PendingCalls ?? []) {
            recording.PendingCallIds.Add(call.CallId);
            recording.QueuedCallIds.Add(call.CallId);
            recording.CallSteps[call.CallId]    = call.Step;
            recording.CallPlanners[call.CallId] = call.Planner;
        }

        recording.BoundarySteps.UnionWith(state.Boundaries ?? []);
        recording.Held = [.. state.Held ?? []];
        recording.HeldResultIds.UnionWith(recording.Held.Select(h => h.EventId));
        foreach (var row in state.UsageRows ?? []) context.UsageRows.Set(row, true);
        foreach (var (held, step) in state.HeldSteps ?? []) context.HeldSteps[held] = step;
        context.Commands.UnionWith(state.Commands ?? []);
        foreach (var (place, call) in state.RunningSteps ?? []) context.RunningSteps[place] = call;
        return context;
    }
}
