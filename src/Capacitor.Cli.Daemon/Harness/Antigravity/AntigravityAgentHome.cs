using System.Collections.Concurrent;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Harness.Antigravity;

/// <summary>
/// The private home a hosted Antigravity agent runs under on either route. It holds the agent's conversation, so it is
/// keyed by the agent alone and outlives the runtime: a restarted daemon resumes the conversation from it. It goes when
/// the agent really ends (<see cref="Release"/>), or at boot when no live or ledgered agent owns it.
/// <para>A reviewer's home is not one of these: it is per launch and goes with its runtime.</para>
/// </summary>
internal static class AntigravityAgentHome {
    const string Prefix = "kcap-antigravity-agent-";

    // Homes whose runtime has not confirmed its children exited; deleting one would leave them writing into an unlinked path.
    static readonly ConcurrentDictionary<string, byte> Occupied = new(StringComparer.Ordinal);

    internal static string PathFor(string stateDir, string agentId) =>
        Path.Combine(AntigravityReviewerHome.RootFor(stateDir), Prefix + AgentFileNames.For(agentId));

    internal static void Occupy(string home) => Occupied[home] = 0;

    /// <summary>Called by a runtime once its children are confirmed gone.</summary>
    internal static void Vacate(string home) => Occupied.TryRemove(home, out _);

    /// <summary>Deletes the agent's home unless a runtime may still be writing into it, which the boot sweep then
    /// collects. A skipped home stays tracked, so a later release cannot delete it under a surviving child either.
    /// Never throws.</summary>
    internal static void Release(string stateDir, string agentId, ILogger log) {
        var home = PathFor(stateDir, agentId);

        if (Occupied.ContainsKey(home)) {
            log.LogWarning("Antigravity: agent {AgentId} ended but its engine or turn children were not confirmed gone; "
                         + "leaving its home {Home} for the startup sweep", agentId, home);
            return;
        }

        if (Path.Exists(home)) AntigravityReviewerHome.Delete(home, stateDir, log);
    }

    /// <summary>Deletes every agent home whose agent is neither live nor ledgered. Never throws.</summary>
    internal static void SweepOrphans(string stateDir, Func<string, bool> isLiveStem, ILogger log) {
        var root = AntigravityReviewerHome.RootFor(stateDir);

        if (!Directory.Exists(root)) return;

        try {
            foreach (var dir in Directory.EnumerateDirectories(root, Prefix + "*")) {
                if (!isLiveStem(Path.GetFileName(dir)[Prefix.Length..])) AntigravityReviewerHome.Delete(dir, stateDir, log);
            }
        } catch (Exception ex) {
            log.LogWarning(ex, "Antigravity agent home sweep: could not enumerate {Root}", root);
        }
    }
}
