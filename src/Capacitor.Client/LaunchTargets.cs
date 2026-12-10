using Capacitor.Cli.Core;
using Capacitor.Remote.Models;

namespace Capacitor.Client;

/// Where a launch may go: this machine's daemon, or a remote daemon the viewer owns, in one of its repositories.
public static class LaunchTargets {
    /// A daemon with the local machine id and the local daemon's own name is this same daemon's registry entry, not a
    /// distinct remote target. Without a machine id a name collision is never a twin, as in LocalDaemonTwin.
    public static bool IsLocalTwin(DaemonInfo daemon, string? localMachineId, string localDaemonName) =>
        localMachineId is { } machine && daemon.MachineId == machine
        && string.Equals(daemon.Name, localDaemonName, StringComparison.Ordinal);

    /// The remote daemons a viewer may launch on: their own, and never this machine's twin entry.
    public static IReadOnlyList<DaemonInfo> OwnRemote(
            IEnumerable<DaemonInfo> daemons, Func<string?, bool> isViewer, string? localMachineId, string localDaemonName) =>
        [.. daemons.Where(d => isViewer(d.OwnerUserId) && !IsLocalTwin(d, localMachineId, localDaemonName))];

    /// The repositories among these paths that are directories now, normalized, each once, in the order given. Off the
    /// caller's thread, since a stat on a dropped network volume can stall. An agent's checkout can be a worktree, so its
    /// path is resolved to the repository's main root first.
    public static Task<List<string>> ExistingRepositoriesAsync(
            IEnumerable<string?> repositories, IEnumerable<string> agentCheckouts, Func<string, string> resolveMainRoot) =>
        Task.Run(() => {
            var seen = new HashSet<string>(PlatformPaths.Comparer);
            var found = new List<string>();
            foreach (var path in repositories.Concat(agentCheckouts.Select(resolveMainRoot))) {
                if (string.IsNullOrEmpty(path)) continue;

                var normalized = PlatformPaths.Normalize(path);
                if (seen.Add(normalized) && Directory.Exists(normalized)) found.Add(normalized);
            }

            return found;
        });
}
