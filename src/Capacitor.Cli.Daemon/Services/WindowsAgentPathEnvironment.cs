using Capacitor.Cli.Core.Setup;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// The search path the daemon started with, followed by the directories a new terminal would search
/// and it does not. Only adds: the startup path came from the installing shell and can hold entries
/// the registry never had, so replacing it would hide a CLI the daemon already found.
/// </summary>
internal sealed class WindowsAgentPathEnvironment(ILoginShellProbe terminal, string? startupPath) : IAgentPathEnvironment {
    const char Separator = ';';

    /// <summary>cmd.exe ignores a PATH longer than this, and a <c>.cmd</c> agent launches through it.</summary>
    const int CmdVariableLimit = 8191;

    public async Task RefreshAsync(CancellationToken ct) {
        // No PATH in the registry adds nothing; a registry that cannot be read throws and leaves the last PATH.
        var current = await terminal.TerminalPathAsync(ct).ConfigureAwait(false);

        var path = Merged(startupPath, current ?? "");
        if (!string.Equals(path, Environment.GetEnvironmentVariable("PATH"), StringComparison.Ordinal))
            Environment.SetEnvironmentVariable("PATH", path);
    }

    /// <summary>Always built from the startup path, so a directory removed from the terminal's leaves again.</summary>
    internal static string Merged(string? startup, string current) {
        var searched = Entries(startup).Select(Normalized).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var head     = (startup ?? "").TrimEnd(Separator, ' ');
        var merged   = head;

        // An entry naming a variable the daemon cannot expand, or a relative one, would let the
        // working directory of a launch supply the executable.
        foreach (var entry in Entries(current).Select(e => e.Trim('"'))) {
            if (!Path.IsPathFullyQualified(entry) || entry.Contains('%') || !searched.Add(Normalized(entry))) continue;

            var next = merged.Length == 0 ? entry : $"{merged}{Separator}{entry}";
            if (next.Length <= CmdVariableLimit) merged = next;
        }

        return ReferenceEquals(merged, head) ? startup ?? "" : merged;
    }

    static IEnumerable<string> Entries(string? path) =>
        (path ?? "").Split(Separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    static string Normalized(string entry) => entry.Trim('"').TrimEnd('\\', '/');
}
