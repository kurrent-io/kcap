namespace Capacitor.Cli.Core.Files;

/// <summary>Finds the files a message can mention, in the folder an agent works in: the repository's files ranked by
/// the query, or a folder's entries when the query names one.</summary>
public sealed class FileSearch(IProcessRunner runner, UserHome home) {
    public const int MaxResults = 50;

    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    const int OutputLimit = 32 * 1024 * 1024;

    /// <param name="outside">Whether a query can name a folder outside <paramref name="directory"/>: one under the home
    /// folder, an absolute one, or one reached through <c>..</c>.</param>
    public async Task<FileSearchResult> SearchAsync(string directory, string query, bool outside, CancellationToken ct) {
        if (FolderOf(query) is not { } folder)
            return new([.. RankRepo(await ListRepoAsync(directory, ct).ConfigureAwait(false), query)], null);
        // The folder listed is the one judged: both follow links before `..`, as the folder itself would be opened.
        var resolved = CanonicalPath.TryResolve(PathOf(directory, folder), out var path);
        if (!outside && !(resolved && Inside(directory, folder, path))) return new([], FileSearchRefusals.Outside);

        var cut = query.LastIndexOf('/') + 1;
        return new([.. RankFolder(resolved ? Entries(path) : [], folder, query[cut..])], null);
    }

    /// <summary>The folder a query lists, or null for a query that searches the repository.</summary>
    public static string? FolderOf(string query) =>
        query is ['/', ..] or ['.', '/', ..] or ['.', '.', '/', ..] or ['~', '/', ..] ? query[..(query.LastIndexOf('/') + 1)] : null;

    /// <summary>The repository's tracked and untracked files, without the ignored ones; empty outside a repository.</summary>
    public async Task<IReadOnlyList<string>> ListRepoAsync(string directory, CancellationToken ct) {
        ProcessResult result;
        try {
            result = await runner.RunBoundedAsync("git", ["-C", directory, "ls-files", "-z", "--cached", "--others", "--exclude-standard"],
                new RunOptions(Timeout: Timeout, CancelMode: CancelMode.KillTree), OutputLimit, ct).ConfigureAwait(false);
        } catch (Exception e) when (e is not OperationCanceledException) {
            return [];
        }
        if (result.TimedOut || result.Oversized || result.ExitCode != 0) return [];

        return [.. result.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>A folder's entries, folders first and each ending in <c>/</c>; empty for one that cannot be read.</summary>
    public IReadOnlyList<string> ListFolder(string directory, string folder) =>
        CanonicalPath.TryResolve(PathOf(directory, folder), out var path) ? Entries(path) : [];

    static IReadOnlyList<string> Entries(string path) {
        try {
            return [
                .. new DirectoryInfo(path).EnumerateFileSystemInfos()
                    .OrderBy(entry => entry is FileInfo)
                    .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(entry => entry is DirectoryInfo ? $"{entry.Name}/" : entry.Name),
            ];
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) {
            return [];
        }
    }

    string PathOf(string directory, string folder) =>
        folder.StartsWith("~/", StringComparison.Ordinal) ? Path.Join(home.Path, folder[2..]) : Path.Combine(directory, folder);

    static bool Inside(string directory, string folder, string path) =>
        !folder.StartsWith("~/", StringComparison.Ordinal) && !Path.IsPathRooted(folder) && CanonicalPath.IsWithin(path, directory);

    /// <summary>A file whose name starts with the query first, then one whose name holds it, then one whose path does;
    /// the shorter path first within each.</summary>
    public static IEnumerable<string> RankRepo(IReadOnlyList<string> paths, string query) {
        return paths.Select(path => (Path: path, Score: Score(path)))
            .Where(m => m.Score >= 0)
            .OrderBy(m => m.Score)
            .ThenBy(m => m.Path.Length)
            .Take(MaxResults)
            .Select(m => m.Path);

        int Score(string path) {
            var name = path[(path.LastIndexOf('/') + 1)..];
            if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 0;
            if (name.Contains(query, StringComparison.OrdinalIgnoreCase)) return 1;

            return path.Contains(query, StringComparison.OrdinalIgnoreCase) ? 2 : -1;
        }
    }

    /// <summary>Entries holding <paramref name="part"/>, those starting with it first, each under <paramref name="folder"/>.
    /// A dotfile is left out until the part starts with a dot.</summary>
    public static IEnumerable<string> RankFolder(IReadOnlyList<string> names, string folder, string part) =>
        names.Where(name => name.Contains(part, StringComparison.OrdinalIgnoreCase) && (part.StartsWith('.') || !name.StartsWith('.')))
            .OrderBy(name => !name.StartsWith(part, StringComparison.OrdinalIgnoreCase))
            .Take(MaxResults)
            .Select(name => folder + name);
}
