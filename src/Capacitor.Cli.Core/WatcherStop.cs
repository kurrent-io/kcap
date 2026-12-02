using System.Runtime.InteropServices;

namespace Capacitor.Cli.Core;

/// <summary>Asks a watcher to run its shutdown path (final drain, tail spool) rather than killing it: SIGTERM on Unix, the
/// stop event on Windows. A watcher stopped this way posts no session end of its own.</summary>
public static partial class WatcherStop {
    const int Sigterm = 15;

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int sys_kill(int pid, int sig);

    /// <summary>False when nothing could be signalled, which leaves a hard kill as the only way to stop it.</summary>
    public static bool Signal(int pid) => SignalTerm(pid) || WatcherStopSignal.TryRequest(pid);

    /// <summary>Asks the watcher for <paramref name="key"/> to stop and returns without waiting for it to go. Signals
    /// nothing a daemon's claim or a recycled pid would make wrong.</summary>
    public static void Request(WatcherPaths paths, string key, TimeProvider time) {
        if (new RecorderClaims(paths.Directory, time).Read(key) is not RecorderClaimState.None) return;

        try {
            var lines = File.ReadAllLines(paths.PidFile(key));

            if (lines.Length == 0 || !int.TryParse(lines[0].Trim(), out var pid) || pid <= 1) return;
            if (lines.Length > 1 && lines[1].Trim() is { Length: > 0 } token && ProcessStartToken.Matches(pid, token) == false) return;

            Signal(pid);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // No pid file, or one that cannot be read: there is no watcher to ask.
        }
    }

    static bool SignalTerm(int pid) {
        if (OperatingSystem.IsWindows()) return false;

        try {
            return sys_kill(pid, Sigterm) == 0;
        } catch {
            return false;
        }
    }
}
