using Capacitor.Cli.Core;

namespace Capacitor.App.Services;

/// <summary>Tells whether the daemon's process has ended. The daemon deletes its pid file as the first step of its
/// teardown, so a missing file is not enough: the processes seen earlier must have ended too.</summary>
internal sealed class DaemonExitWatch(DaemonStore store, string daemonName) {
    readonly Lock _lock = new();
    readonly Dictionary<int, string?> _seen = [];

    /// <param name="pid">A process that answered as this daemon; null when it did not say.</param>
    public void Saw(int? pid) {
        if (pid is { } id) Remember(id, ProcessStartToken.ForPid(id));
    }

    /// <summary>The pid the daemon's pid file names, while that process is alive; null otherwise.</summary>
    public int? LivePid() => ReadFile().LivePid;

    public DaemonPresence Read() {
        var file = ReadFile();
        if (!file.Known || file.LivePid is not null) return DaemonPresence.MayBeRunning;

        lock (_lock) {
            foreach (var (pid, token) in _seen.ToList())
                if (!DaemonPidLiveness.IsAlive(pid, token)) _seen.Remove(pid);
            return _seen.Count == 0 ? DaemonPresence.Gone : DaemonPresence.Ending;
        }
    }

    // The file's own token is kept, since one sampled now could describe a later process given the same pid. A token in
    // an older daemon's format cannot be compared, so only then is one sampled.
    (bool Known, int? LivePid) ReadFile() {
        var (known, token, livePid) = DaemonPidLiveness.Read(store, daemonName);
        if (livePid is { } pid) Remember(pid, token is not null && ProcessStartToken.Matches(pid, token) is not null ? token : ProcessStartToken.ForPid(pid));
        return (known, livePid);
    }

    void Remember(int pid, string? token) {
        lock (_lock) _seen[pid] = token;
    }
}
