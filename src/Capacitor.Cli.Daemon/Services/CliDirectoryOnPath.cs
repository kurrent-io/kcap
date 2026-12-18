namespace Capacitor.Cli.Daemon.Services;

/// <summary>A unit's search path is captured when the unit is installed, which can be before a directory holding a CLI
/// was put on the user's, and nothing rewrites the unit when it is. On Windows that is kcap's own, whose plugin's hooks
/// start <c>kcap.exe</c> by name; on Linux <c>~/.local/bin</c>, where vendors install theirs and which a login shell
/// searches only once it exists.</summary>
static class CliDirectoryOnPath {
    /// <summary><paramref name="path"/> with <paramref name="cliDirectory"/> searched last, so a CLI the user put
    /// ahead of it still wins; null when the directory is already searched.</summary>
    internal static string? Appended(string? path, string cliDirectory, char separator = ';') {
        var directory = Trimmed(cliDirectory);
        if (directory.Length == 0) return null;

        var entries = (path ?? "").Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Any(e => string.Equals(Trimmed(e), directory, StringComparison.OrdinalIgnoreCase))) return null;

        return entries.Length == 0 ? directory : $"{path!.TrimEnd(separator, ' ')}{separator}{directory}";
    }

    static string Trimmed(string directory) => directory.Trim().TrimEnd('\\', '/');
}
