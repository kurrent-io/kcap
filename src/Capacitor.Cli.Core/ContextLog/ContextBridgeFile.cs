namespace Capacitor.Cli.Core.ContextLog;

/// <summary>The reading half of the one-shot file that carries a context bridge URL.</summary>
public static class ContextBridgeFile {
    /// <summary>The trimmed contents of <paramref name="path"/>, deleting the file once read; null when it is absent, empty or unreadable.</summary>
    public static string? ReadOnce(string? path) {
        if (string.IsNullOrEmpty(path)) return null;

        string content;
        try {
            content = File.ReadAllText(path).Trim();
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return null;
        }

        try {
            File.Delete(path);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // The daemon deletes it again when the agent stops.
        }

        return content.Length == 0 ? null : content;
    }
}
