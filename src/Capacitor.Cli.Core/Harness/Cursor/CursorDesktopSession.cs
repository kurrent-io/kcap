using System.Text.Json;

namespace Capacitor.Cli.Core.Harness.Cursor;

/// <summary>What Grok Build's desktop app records about a session in its <c>meta.json</c>.</summary>
public sealed record CursorDesktopSession(string? Workspace, DateTimeOffset? StartedAt) {
    static readonly long LatestUnixMs = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    /// <summary>The app's record of <paramref name="sessionId"/>, or null when there is none to read.</summary>
    public static CursorDesktopSession? Read(CursorPaths paths, string sessionId) {
        if (!Guid.TryParse(sessionId, out var id)) return null;

        try {
            using var doc = JsonDocument.Parse(File.ReadAllTextShared(Path.Combine(paths.DesktopSessionsDir, id.ToString("D"), "meta.json")));

            var workspace = doc.RootElement.Arr("workspacePaths") is { } folders && folders.GetArrayLength() > 0 && folders[0].IsString
                ? folders[0].GetString()
                : null;
            var started = doc.RootElement.Num("createdAtMs") is { } ms && ms > 0 && ms <= LatestUnixMs
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                : (DateTimeOffset?)null;

            return new CursorDesktopSession(workspace, started);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
            return null;
        }
    }
}
