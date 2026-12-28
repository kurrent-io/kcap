using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Recording;

namespace Capacitor.Cli;

/// <summary>Which daemon a hook outside any hosted agent hands a session to, and what it tells that daemon: what it
/// resolved, for the daemon to hold against its own. The session's process and transcript layout are read only once the
/// daemon has said it takes terminal sessions.</summary>
/// <param name="daemonName">The daemon this hook's profile names, as <c>kcap daemon</c> resolves it.</param>
/// <param name="claudeHomeOf">The Claude config directory a Claude transcript belongs to.</param>
/// <param name="processOf">The process a source of the vendor follows, given the one a caller names or null for that
/// vendor's agent this hook runs under; null when there is none to follow.</param>
public sealed class TerminalHandOff(
        string daemonName, string profile, string? serverUrl, string configDir, string watcherDir,
        Func<string, string> claudeHomeOf, Func<string, int?, ProcessIncarnation?> processOf) {
    public string DaemonName => daemonName;

    /// <summary>Whether a daemon records <paramref name="source"/> for a terminal session: any of Claude's, and a Cursor
    /// session's own. A Cursor subagent's transcript sits beside its parent's under its own id, so nothing in its path ties
    /// it to the session it is handed for, and it stays with a watcher.</summary>
    public static bool Takes(RecordingSource source) => source.Vendor == "claude" || source is { Vendor: "cursor", AgentId: null };

    /// <summary>Null when the daemon has nothing to end the source with, or nothing to send it to: the hook then starts a
    /// watcher, which has the same server and its own parent monitor.</summary>
    public RecordTerminalSourceDto? Describe(RecordingSource source, bool skipTitle, int? follows) {
        if (serverUrl is not { Length: > 0 } || processOf(source.Vendor, follows) is not { } process) return null;

        return new RecordTerminalSourceDto(
            source.SessionId, source.AgentId, source.TranscriptPath, source.Vendor, source.Cwd, skipTitle,
            profile, serverUrl, configDir, watcherDir, source.Vendor == "claude" ? claudeHomeOf(source.TranscriptPath) : null, process.Pid, process.StartToken);
    }
}
