namespace Capacitor.Cli.Core.Harness.Kiro;

/// <summary>
/// Sessions Kiro runs on its KAS backend: <c>&lt;sessions root&gt;/&lt;workspace hash&gt;/sess_&lt;uuid&gt;/</c>,
/// holding <c>session.json</c> and <c>messages.jsonl</c>. The workspace hash is not derivable from
/// anything a hook sees, so a session is found by its directory name.
/// </summary>
public static class KiroKasSessions {
    public const string MessagesFile = "messages.jsonl";
    public const string MetadataFile = "session.json";

    public static string DirName(Guid id) => KiroSessionId.KasPrefix + id.ToString("D");

    public static string? Find(string sessionsRoot, Guid id) {
        var name = DirName(id);

        try {
            foreach (var workspace in Directory.EnumerateDirectories(sessionsRoot)) {
                var dir = Path.Combine(workspace, name);
                if (Directory.Exists(dir)) return dir;
            }
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            // A missing or unreadable root holds no KAS session.
        }

        return null;
    }

    /// <summary>Every KAS session directory under the root with its id.</summary>
    public static IEnumerable<(Guid Id, string Dir)> Enumerate(string sessionsRoot) {
        foreach (var workspace in Directories(sessionsRoot, "*"))
        foreach (var dir in Directories(workspace, KiroSessionId.KasPrefix + "*")) {
            if (KiroSessionId.TryParse(Path.GetFileName(dir), out var id)) yield return (id, dir);
        }
    }

    /// <summary>An unreadable or vanished directory holds nothing, and costs none of its siblings.</summary>
    static List<string> Directories(string parent, string pattern) {
        try {
            return Directory.EnumerateDirectories(parent, pattern).ToList();
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return [];
        }
    }

    public static string MessagesPath(string sessionDir) => Path.Combine(sessionDir, MessagesFile);

    public static string MetadataPath(string sessionDir) => Path.Combine(sessionDir, MetadataFile);

    /// <summary>Whether a transcript path is a KAS session's log rather than a Kiro CLI one.</summary>
    public static bool IsMessagesPath(string transcriptPath) =>
        Path.GetFileName(transcriptPath) == MessagesFile
     && Path.GetFileName(Path.GetDirectoryName(transcriptPath)) is { } dir
     && dir.StartsWith(KiroSessionId.KasPrefix, StringComparison.Ordinal);

    /// <summary>The metadata beside a session's log, for either layout: <c>session.json</c> for KAS,
    /// <c>{id}.json</c> for Kiro CLI.</summary>
    public static string MetadataFor(string transcriptPath) =>
        IsMessagesPath(transcriptPath)
            ? MetadataPath(Path.GetDirectoryName(transcriptPath)!)
            : Path.ChangeExtension(transcriptPath, ".json");
}
