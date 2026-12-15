namespace Capacitor.Cli.Harness.Cursor;

/// <summary>Cursor writes a subagent's transcript under its parent's: <c>agent-transcripts/&lt;parent&gt;/subagents/&lt;child&gt;.jsonl</c>.
/// The directory is the only parent link: the child fires no sessionStart of its own.</summary>
public static class CursorSubagentTranscripts {
    /// <summary>Each subagent transcript under <paramref name="parentSessionDir"/>, keyed by the child's dashless session id.
    /// A file not named for a session id, or named for the parent itself, is not a child.</summary>
    public static IReadOnlyList<(string ChildSessionId, string TranscriptPath)> Under(string parentSessionDir) {
        var subagentsDir = Path.Combine(parentSessionDir, "subagents");

        if (!Guid.TryParse(Path.GetFileName(parentSessionDir), out var parent) || !Directory.Exists(subagentsDir)) return [];

        var found = new List<(string, string)>();

        try {
            foreach (var jsonl in Directory.EnumerateFiles(subagentsDir, "*.jsonl")) {
                var name = Path.GetFileNameWithoutExtension(jsonl);
                if (!Guid.TryParse(name, out var child) || child == parent) continue;

                found.Add((CursorImportSource.NormalizeCursorSessionId(name), jsonl));
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // An unreadable subagents directory costs its children, not the parent's import.
        }

        return found;
    }
}
