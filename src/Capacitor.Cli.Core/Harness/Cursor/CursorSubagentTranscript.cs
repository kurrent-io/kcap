namespace Capacitor.Cli.Core.Harness.Cursor;

/// <summary>Cursor writes a subagent's transcript under its parent's: <c>agent-transcripts/&lt;parent&gt;/subagents/&lt;child&gt;.jsonl</c>.</summary>
public static class CursorSubagentTranscript {
    /// <summary>The parent's session id when <paramref name="transcriptPath"/> is <paramref name="sessionId"/>'s transcript
    /// as a subagent, otherwise null.</summary>
    public static string? ParentOf(string transcriptPath, string sessionId) {
        if (!Guid.TryParse(sessionId, out var child)
         || !Guid.TryParse(Path.GetFileNameWithoutExtension(transcriptPath), out var named) || named != child)
            return null;

        var subagents = Path.GetDirectoryName(transcriptPath);
        if (subagents is null || !Path.GetFileName(subagents).Equals("subagents", StringComparison.Ordinal)) return null;

        var parentDir = Path.GetDirectoryName(subagents);
        if (parentDir is null || !Guid.TryParse(Path.GetFileName(parentDir), out var parent) || parent == child) return null;

        var transcripts = Path.GetDirectoryName(parentDir);

        return transcripts is not null && Path.GetFileName(transcripts).Equals("agent-transcripts", StringComparison.Ordinal)
            ? Path.GetFileName(parentDir)
            : null;
    }

    /// <summary>Where <paramref name="sessionId"/>'s transcript sits as a subagent under any project in
    /// <paramref name="projectsDir"/>, or null. Cursor sends a subagent's hooks with no transcript path, and a
    /// project's folder name cannot be derived from its workspace path, so every project is searched.</summary>
    public static string? Find(string projectsDir, string sessionId) {
        if (!Guid.TryParse(sessionId, out var child)) return null;

        var file = child.ToString("D") + ".jsonl";
        try {
            foreach (var project in Directory.EnumerateDirectories(projectsDir)) {
                if (FindIn(Path.Combine(project, "agent-transcripts"), file, sessionId) is { } found) return found;
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return null;
        }

        return null;
    }

    static string? FindIn(string transcripts, string file, string sessionId) {
        try {
            if (!Directory.Exists(transcripts)) return null;

            foreach (var parentDir in Directory.EnumerateDirectories(transcripts)) {
                var candidate = Path.Combine(parentDir, "subagents", file);
                if (File.Exists(candidate) && ParentOf(candidate, sessionId) is not null) return candidate;
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return null;
        }

        return null;
    }
}
