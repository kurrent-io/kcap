using System.Text.RegularExpressions;

namespace Capacitor.Cli.Core.Harness.Cursor;

/// <summary>Grok Build's desktop app writes a session's transcript under <see cref="CursorPaths.DesktopProjectsDir"/>, and
/// its hooks name none.</summary>
public static partial class CursorDesktopTranscript {
    const int LongestPlainFolderName = 255;

    /// <summary>The transcript the app has written for <paramref name="sessionId"/> under any project, or null.</summary>
    public static string? Find(CursorPaths paths, string sessionId) {
        if (!Guid.TryParse(sessionId, out var id)) return null;

        try {
            return Directory.EnumerateDirectories(paths.DesktopProjectsDir)
                .Select(project => In(project, id))
                .FirstOrDefault(File.Exists);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    /// <summary>The transcript of <paramref name="sessionId"/>, or where the app will write it when the first turn ends. Null
    /// when the app does not hold the session or the folder cannot be told from <paramref name="workspace"/>. For a top-level
    /// session only: a subagent's is filed under its parent's.</summary>
    public static string? Expected(CursorPaths paths, string sessionId, string? workspace) {
        if (!Guid.TryParse(sessionId, out var id)) return null;
        if (!Directory.Exists(Path.Combine(paths.DesktopSessionsDir, id.ToString("D")))) return null;
        if (Find(paths, sessionId) is { } written) return written;
        if (workspace is null) return null;

        // The app names a folder by a hash when this comes out empty, and by a shortened name and a hash when it is too long.
        var project = NotAlphanumeric().Replace(workspace, "-").Trim('-');

        return project.Length is 0 or > LongestPlainFolderName ? null : In(Path.Combine(paths.DesktopProjectsDir, project), id);
    }

    static string In(string project, Guid session) {
        var name = session.ToString("D");

        return Path.Combine(project, "agent-transcripts", name, name + ".jsonl");
    }

    [GeneratedRegex("[^a-zA-Z0-9]+")]
    private static partial Regex NotAlphanumeric();
}
