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
    internal BoundedMap<AntigravityToolStep> HeldSteps { get; } = new(256);

    /// The calls not answered yet that run a command.
    internal BoundedMap<bool> Commands { get; } = new(256);

    /// The call each step still running answers, by its place in the conversation.
    internal BoundedMap<string> RunningSteps { get; } = new(64);

    /// Drops what the recording projection keeps only for a line delivered twice, which a fact source does not do.
    internal void Trim() {
        var recording = Recording;
        recording.Claimed.Clear();
        recording.PairedCallIds.Clear();
        recording.UsageTimes.Clear();
        recording.HeldResultIds.IntersectWith(recording.Held.Select(h => h.EventId));
        recording.QueuedCallIds.IntersectWith(recording.PendingCallIds);
        foreach (var answered in recording.CallSteps.Keys.Except(recording.PendingCallIds).ToList()) {
            recording.CallSteps.Remove(answered);
            recording.CallPlanners.Remove(answered);
        }

        while (recording.BoundarySteps.Count > MaxBoundaries) recording.BoundarySteps.Remove(recording.BoundarySteps.Min);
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
        HeldSteps     = HeldSteps.Save(),
        Commands      = Commands.Save()?.Keys.ToList(),
        RunningSteps  = RunningSteps.Save(),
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
        context.HeldSteps.Load(state.HeldSteps);
        foreach (var call in state.Commands ?? []) context.Commands.Set(call, true);
        context.RunningSteps.Load(state.RunningSteps);
        return context;
    }
}
