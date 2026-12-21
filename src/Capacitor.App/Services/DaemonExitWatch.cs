using Capacitor.Cli.Core;

namespace Capacitor.App.Services;

/// <summary>Tells whether the daemon's process has ended. The daemon deletes its pid file as the first step of its
/// teardown, so a missing file is not enough: the processes seen earlier must have ended too.</summary>
internal sealed class DaemonExitWatch(DaemonStore store, string daemonName) {
    readonly Lock _lock = new();
    readonly Dictionary<int, string?> _seen = [];

    /// <param name="pid">A process that answered as this daemon; null when it did not say.</param>
    public void Saw(int? pid) {
        if (pid is not { } id) return;
        var token = ProcessStartToken.ForPid(id);
        lock (_lock) _seen[id] = token;
    }

    public DaemonPresence Read() {
        var file = DaemonPidLiveness.Read(store, daemonName);
        Saw(file.LivePid);
        if (!file.Known || file.LivePid is not null) return DaemonPresence.MayBeRunning;

        lock (_lock) {
            foreach (var (pid, token) in _seen.ToList())
                if (!DaemonPidLiveness.IsAlive(pid, token)) _seen.Remove(pid);
            return _seen.Count == 0 ? DaemonPresence.Gone : DaemonPresence.Ending;
        }
    }
}
