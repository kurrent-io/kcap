using System.Text.Json;

namespace Capacitor.Cli.Core.Resume;

/// <summary>
/// What a keep-agents stop could not keep, written by the stopping daemon and taken by the command that stopped it.
/// The command clears it before asking, so a report it reads is this stop's.
/// </summary>
public static class KeepStopReport {
    public const string LedgerUnavailable  = "its resume record could not be written";
    public const string LedgerLocked       = "another process held its resume record";
    public const string NotResumable       = "the next start does not resume this kind of agent";
    public const string AlreadyStopping    = "it was already stopping";
    public const string SessionEnded       = "its session had already ended; `kcap agent resume` can still bring it back";
    public const string NoSessionToReopen  = "it had no session to reopen";

    public static void Write(DaemonStore store, string daemonName, IReadOnlyList<UnkeptAgent> unkept) {
        var path = store.KeepStopReportPath(daemonName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];

        File.WriteAllText(temp, JsonSerializer.Serialize([.. unkept], KeepStopReportJsonContext.Default.UnkeptAgentArray));
        File.Move(temp, path, overwrite: true);
    }

    public static void Clear(DaemonStore store, string daemonName) {
        try {
            File.Delete(store.KeepStopReportPath(daemonName));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // A report left behind is read as this stop's; the daemon overwrites it at its stop.
        }
    }

    /// <summary>The report, removed as it is read; null when there is none or it cannot be read.</summary>
    public static IReadOnlyList<UnkeptAgent>? Take(DaemonStore store, string daemonName) {
        var path = store.KeepStopReportPath(daemonName);

        try {
            var unkept = JsonSerializer.Deserialize(File.ReadAllText(path), KeepStopReportJsonContext.Default.UnkeptAgentArray);
            File.Delete(path);

            return unkept;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
            return null;
        }
    }

    /// <summary>One line per agent the stop ended, for the stopping command to print.</summary>
    public static IEnumerable<string> Describe(IReadOnlyList<UnkeptAgent> unkept) =>
        unkept.Select(a => $"Could not keep agent {a.AgentId}{(string.IsNullOrWhiteSpace(a.Title) ? "" : $" ({a.Title})")}: {a.Reason}. It was ended.");
}
