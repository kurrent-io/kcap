using System.Diagnostics;
using Capacitor.Cli.Core;

namespace Capacitor.App.Services;

/// Whether the daemon's pid file names a live process. A token that cannot be compared counts as
/// live: a wrong answer only makes the uninstall warn needlessly, or holds the footer's Start back
/// for the bounded grace a starting daemon gets.
public static class DaemonPidLiveness {
    /// Every daemon in the store whose pid file names a live process.
    public static IReadOnlyList<string> LiveDaemons(DaemonStore store) =>
        [.. store.EnumerateNames().Where(name => IsRunning(store, name))];

    public static bool IsRunning(DaemonStore store, string daemonName) => LivePid(store, daemonName) is not null;

    /// The pid the daemon's pid file names, while that process is alive; null otherwise.
    public static int? LivePid(DaemonStore store, string daemonName) => Read(store, daemonName).LivePid;

    /// Known is false when the file is there but cannot be read or parsed, so it says nothing about a daemon.
    internal static (bool Known, string? Token, int? LivePid) Read(DaemonStore store, string daemonName) {
        string[] lines;
        try {
            using var stream = new FileStream(store.PidPath(daemonName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        } catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) {
            return (true, null, null);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return (false, null, null);
        }

        if (lines.Length == 0 || !int.TryParse(lines[0], out var pid) || pid <= 0) return (false, null, null);
        var token = lines.Length > 1 ? lines[1] : null;
        return (true, token, IsAlive(pid, token) ? pid : null);
    }

    /// <param name="token">The process's start token, which tells it from a later one given the same pid; null when
    /// none was recorded.</param>
    internal static bool IsAlive(int pid, string? token) {
        if (token is not null && ProcessStartToken.Matches(pid, token) is { } matched) return matched;

        try {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) {
            return false;
        }
    }
}
