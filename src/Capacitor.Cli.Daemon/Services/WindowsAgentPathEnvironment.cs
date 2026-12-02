using Capacitor.Cli.Core.Setup;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// The search path the daemon started with, followed by the directories a new terminal would search
/// and it does not. Only adds: the startup path came from the installing shell and can hold entries
/// the registry never had, so replacing it would hide a CLI the daemon already found.
/// </summary>
internal sealed class WindowsAgentPathEnvironment(ILoginShellProbe terminal, string? startupPath) : IAgentPathEnvironment {
    const char Separator = ';';

    public async Task RefreshAsync(CancellationToken ct) {
        var current = await terminal.TerminalPathAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(current)) return;

        var path = Merged(startupPath, current);
        if (!string.Equals(path, Environment.GetEnvironmentVariable("PATH"), StringComparison.Ordinal))
            Environment.SetEnvironmentVariable("PATH", path);
    }

    /// <summary>Always built from the startup path, so a directory removed from the terminal's leaves again.</summary>
    internal static string Merged(string? startup, string current) {
        var searched = Entries(startup).Select(Normalized).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // An entry naming a variable the daemon cannot expand, or a relative one, would let the
        // working directory of a launch supply the executable.
        var added = Entries(current)
            .Select(e => e.Trim('"'))
            .Where(e => Path.IsPathFullyQualified(e) && searched.Add(Normalized(e)))
            .ToArray();

        if (added.Length == 0) return startup ?? "";
        var head = (startup ?? "").TrimEnd(Separator, ' ');
        return head.Length == 0 ? string.Join(Separator, added) : $"{head}{Separator}{string.Join(Separator, added)}";
    }

    static IEnumerable<string> Entries(string? path) =>
        (path ?? "").Split(Separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    static string Normalized(string entry) => entry.Trim('"').TrimEnd('\\', '/');
}
