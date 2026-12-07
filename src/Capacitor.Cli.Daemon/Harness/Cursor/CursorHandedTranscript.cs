using Capacitor.Cli.Core;

namespace Capacitor.Cli.Daemon.Harness.Cursor;

/// <summary>What a terminal hook says about a Cursor transcript, checked ahead of the daemon reading it, for the reason
/// Claude's <c>HandedTranscript</c> is. Cursor files a session at
/// <c>&lt;projects&gt;/&lt;workspace&gt;/agent-transcripts/&lt;id&gt;/&lt;id&gt;.jsonl</c>.</summary>
internal static class CursorHandedTranscript {
    /// <summary>The file at <paramref name="path"/> with its links followed, which is what to read, when it is
    /// <paramref name="session"/>'s transcript under <paramref name="projects"/>. Null when it isn't.</summary>
    public static string? Locate(string path, string session, string projects) {
        if (!Path.IsPathFullyQualified(path) || Path.GetExtension(path) != ".jsonl") return null;
        if (!CanonicalPath.TryResolve(path, out var resolved) || !CanonicalPath.TryResolve(projects, out var root)) return null;
        if (Path.GetExtension(resolved) != ".jsonl") return null;

        var name        = Path.GetFileNameWithoutExtension(resolved);
        var sessionDir  = Path.GetDirectoryName(resolved);
        var transcripts = Path.GetDirectoryName(sessionDir);
        var workspace   = Path.GetDirectoryName(transcripts);

        return SessionIds.Canonical(name) == session
            && PathComparison.Equal(Path.GetFileName(sessionDir), name)
            && PathComparison.Equal(Path.GetFileName(transcripts), "agent-transcripts")
            && Path.GetDirectoryName(workspace) is { } parent && PathComparison.Equal(parent, root)
                ? resolved
                : null;
    }
}
