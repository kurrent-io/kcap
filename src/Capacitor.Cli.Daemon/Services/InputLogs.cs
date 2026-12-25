using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>One <see cref="InputLog"/> per recorded source, shared by the runtime that writes the session's messages
/// and the recorder that stamps its rows, under the daemon's owner-only state directory</summary>
/// <param name="forHistory">This machine's history reads the logs too, and can be far behind the server: a log it has yet to
/// read is kept however long that takes.</param>
internal sealed class InputLogs(string directory, TimeProvider time, bool forHistory, ILogger logger) {
    readonly Lock _gate = new();
    readonly Dictionary<string, InputLog> _logs = new(StringComparer.Ordinal);

    /// <summary>The log for <paramref name="key"/>, loaded from its file when this daemon holds none yet</summary>
    public InputLog Open(string key) {
        lock (_gate) return OpenLocked(key);
    }

    /// <summary>The log a launch opened for <paramref name="key"/>, or one the last daemon left on disk. Null for a
    /// source no runtime of this daemon or the last one writes messages for</summary>
    public InputLog? Find(string key) {
        lock (_gate) return FindLocked(key);
    }

    InputLog? FindLocked(string key) => _logs.GetValueOrDefault(key) ?? (IsLeft(PathFor(key)) ? OpenLocked(key) : null);

    // History can't do without one that is there and out of reach.
    bool IsLeft(string path) => forHistory ? InputLog.MayBeAt(path) : File.Exists(path);

    InputLog OpenLocked(string key) {
        if (!_logs.TryGetValue(key, out var log)) _logs[key] = log = new InputLog(PathFor(key), time, logger, forHistory, key);

        return log;
    }

    /// <summary>The source is finished. A log history has yet to read stays for whoever records the source next</summary>
    public void Delete(string key) {
        lock (_gate) {
            if (forHistory && FindLocked(key) is { IsOwed: true }) return;

            if (_logs.Remove(key, out var log)) log.Retire();

            try {
                InputLog.DeleteAt(PathFor(key));
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                // A file left behind holds hashes only, and the next launch of the session resets it.
            }
        }
    }

    /// <summary>A log nobody wrote for this long is a session that stopped part-way and never came back. All it could
    /// still stamp is what that session left unacknowledged, and a row that goes without goes on as unstamped.</summary>
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>Deletes each log last written longer than <see cref="Retention"/> ago, but not one this daemon holds open,
    /// one of <paramref name="keep"/>, the sources a boot restores, or one history has yet to read. One it cannot delete
    /// waits for the next boot.</summary>
    /// <param name="isDisabled">Whether a session keeps no history any more, so that nobody reads its log.</param>
    public void Reap(Func<string, bool> isDisabled, IEnumerable<string> keep) {
        var now = time.GetUtcNow();

        lock (_gate) {
            var kept = keep.Concat(_logs.Keys).Select(PathFor).ToHashSet(StringComparer.Ordinal);

            try {
                foreach (var found in Directory.EnumerateFiles(directory).ToArray()) {
                    // One moved aside can be all there is of a log.
                    var file = found.EndsWith(InputLog.AsideSuffix, StringComparison.Ordinal) ? found[..^InputLog.AsideSuffix.Length] : found;
                    if (!file.EndsWith(".json", StringComparison.Ordinal)) continue;

                    try {
                        if (kept.Contains(file) || now - InputLog.LastWrittenAt(file) <= Retention) continue;
                        if (forHistory && InputLog.IsOwedAt(file) && !isDisabled(Path.GetFileNameWithoutExtension(file))) continue;

                        InputLog.DeleteAt(file);
                    } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                        logger.LogDebug(ex, "Could not delete the stale input log {File}", file);
                    }
                }
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                // No directory yet, so no log to delete.
            }
        }
    }

    internal string PathFor(string key) => Path.Combine(directory, $"{FileName(key)}.json");

    // A key is a session id, which a vendor spells: anything that isn't plainly a file name is hashed into one.
    static string FileName(string key) =>
        key.Length is > 0 and <= 128 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? key
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
