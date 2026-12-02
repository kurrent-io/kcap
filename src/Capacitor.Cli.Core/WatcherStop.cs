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

    /// <summary>Records that the daemon stopped <paramref name="agentId"/> keeping its session for a relaunch, so an end the
    /// agent's own hook hands over as it exits is not taken for the session's.</summary>
    public static void MarkKept(WatcherPaths paths, string key, string agentId) {
        try {
            Directory.CreateDirectory(paths.Directory);
            File.WriteAllText(paths.KeptStopFile(key), agentId);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // Without the mark that end is posted, as it is for any stop.
        }
    }

    /// <summary>The agent last stopped keeping <paramref name="key"/>'s session, or null.</summary>
    public static string? KeptAgent(WatcherPaths paths, string key) {
        try {
            return File.ReadAllText(paths.KeptStopFile(key)).Trim() is { Length: > 0 } agentId ? agentId : null;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return null;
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
