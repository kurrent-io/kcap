namespace Capacitor.Cli.Core.ContextLog;

/// <summary>The reading half of the file that carries a context bridge URL. It is left in place, so a respawned server
/// reads it again; the daemon deletes it when the agent stops.</summary>
public static class ContextBridgeFile {
    /// <summary>The trimmed contents of <paramref name="path"/>; null when it is absent, empty or unreadable.</summary>
    public static string? Read(string? path) {
        if (string.IsNullOrEmpty(path)) return null;

        string content;
        try {
            content = File.ReadAllText(path).Trim();
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return null;
        }

        return content.Length == 0 ? null : content;
    }
}
