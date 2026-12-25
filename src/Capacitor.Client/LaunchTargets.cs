using Capacitor.Cli.Core;
using Capacitor.Remote.Models;

namespace Capacitor.Client;

/// Where a launch may go: this machine's daemon, or a remote daemon the viewer owns, in one of its repositories.
public static class LaunchTargets {
    /// A daemon with the local machine id and the local daemon's own name is this same daemon's registry entry, not a
    /// distinct remote target. Without a machine id a name collision is never a twin, as in LocalDaemonTwin.
    public static bool IsLocalTwin(DaemonInfo daemon, string? localMachineId, string localDaemonName) =>
        localMachineId is not null && daemon.MachineId == localMachineId
        && string.Equals(daemon.Name, localDaemonName, StringComparison.Ordinal);

    /// The remote daemons a viewer may launch on: their own, and never this machine's twin entry.
    public static IReadOnlyList<DaemonInfo> OwnRemote(
            IEnumerable<DaemonInfo> daemons, Func<string?, bool> isViewer, string? localMachineId, string localDaemonName) =>
        [.. daemons.Where(d => isViewer(d.OwnerUserId) && !IsLocalTwin(d, localMachineId, localDaemonName))];

    /// This machine's daemon in the server's listing: its twin row whatever owner it carries, since the listing includes a
    /// daemon still registered under a claimed legacy id. Without a twin (a daemon that predates machine ids lists none),
    /// the viewer's own daemon of that name, or with the viewer unknown the one daemon of that name.
    public static DaemonInfo? LocalEntry(
            IReadOnlyList<DaemonInfo> daemons, string? localMachineId, string localDaemonName, Func<string?, bool>? isViewer) =>
        OnlyRow(daemons, d => IsLocalTwin(d, localMachineId, localDaemonName))
        ?? (isViewer is null
            ? OnlyRow(daemons, d => string.Equals(d.Name, localDaemonName, StringComparison.Ordinal))
            : OwnEntry(daemons, localDaemonName, isViewer));

    /// The viewer's own daemon of this name; null with the viewer unknown.
    public static DaemonInfo? OwnEntry(IReadOnlyList<DaemonInfo> daemons, string name, Func<string?, bool>? isViewer) =>
        isViewer is null ? null : daemons.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.Ordinal) && isViewer(d.OwnerUserId));

    /// Two matching rows cannot be told apart, so they match nothing.
    static DaemonInfo? OnlyRow(IReadOnlyList<DaemonInfo> daemons, Func<DaemonInfo, bool> matches) {
        DaemonInfo? match = null;
        foreach (var d in daemons) {
            if (!matches(d)) continue;
            if (match is not null) return null;
            match = d;
        }
        return match;
    }

    /// The repositories among these paths that are directories now, normalized, each once, in the order given. The paths
    /// are enumerated off the caller's thread, since a stat on a dropped network volume can stall, and so can a lazy
    /// sequence that resolves a worktree to its repository.
    public static Task<List<string>> ExistingRepositoriesAsync(IEnumerable<string?> paths) =>
        Task.Run(() => {
            var seen = new HashSet<string>(PlatformPaths.Comparer);
            var found = new List<string>();
            foreach (var path in paths) {
                if (string.IsNullOrEmpty(path)) continue;

                var normalized = PlatformPaths.Normalize(path);
                if (seen.Add(normalized) && Directory.Exists(normalized)) found.Add(normalized);
            }

            return found;
        });
}
