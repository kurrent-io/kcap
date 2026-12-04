using Capacitor.Cli.Core.Harness.Codex;

namespace Capacitor.Cli.Daemon.Harness.Codex;

/// <summary>
/// What a read-only Codex agent may read, as a Codex permissions profile: the disk outside the user's home, the
/// worktree, its repository's git store and the attachments it is given. Codex's read-only sandbox otherwise reads the
/// whole disk, and web search would let what it read leave in a URL, so search is off. The profile governs only while
/// the launch sends no legacy sandbox: a <c>sandbox</c> on thread start or a <c>sandboxPolicy</c> on a turn replaces it.
/// </summary>
internal static class CodexGuestPermissions {
    public const string Profile = "kcap-guest";

    /// <summary>The <c>-c</c> overrides. <paramref name="executable"/> is the codex binary as launched: Codex re-executes it
    /// inside the sandbox, so every directory on its symlink chain stays readable.</summary>
    public static IReadOnlyList<string> Args(string home, string worktree, string? executable, string? attachments) {
        var read = new List<string>();
        if (executable is not null) read.AddRange(ExecutableDirectories(executable));
        if (GitCommonDirectory(worktree) is { } git) read.Add(git);
        if (attachments is not null) read.Add(attachments);

        var entries = new List<string> { $"{CodexToml.Quote(":root")}=\"read\"", $"{CodexToml.Quote(home)}=\"deny\"", $"{CodexToml.Quote(":project_roots")}=\"read\"" };
        entries.AddRange(read.Distinct(StringComparer.Ordinal).Select(path => $"{CodexToml.Quote(path)}=\"read\""));

        return [
            "-c", $"default_permissions=\"{Profile}\"",
            "-c", $"permissions.{Profile}.filesystem={{{string.Join(',', entries)}}}",
            "-c", "web_search=\"disabled\"",
        ];
    }

    /// <summary>The directory of each link on the way from <paramref name="path"/> to the real file, and the real file's.</summary>
    internal static IReadOnlyList<string> ExecutableDirectories(string path) {
        var dirs    = new List<string>();
        var current = Path.GetFullPath(path);

        for (var hop = 0; hop < 32; hop++) {
            if (FirstLink(current) is not var (link, target)) {
                if (Path.GetDirectoryName(current) is { } dir) dirs.Add(dir);
                break;
            }
            if (Path.GetDirectoryName(link) is { } linkDir) dirs.Add(linkDir);
            current = Path.GetFullPath(Path.Join(target, current[link.Length..]));
        }

        return dirs;
    }

    static (string Link, string Target)? FirstLink(string path) {
        var root = Path.GetPathRoot(path) ?? "";
        var prefix = root;

        foreach (var part in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)) {
            prefix = Path.Join(prefix, part);
            if (new FileInfo(prefix).LinkTarget is { } target)
                return (prefix, Path.IsPathRooted(target) ? target : Path.Join(Path.GetDirectoryName(prefix), target));
        }

        return null;
    }

    /// <summary>A linked worktree keeps its history in the main repository's <c>.git</c>, which may sit in the home.</summary>
    internal static string? GitCommonDirectory(string worktree) {
        try {
            var dotGit = Path.Join(worktree, ".git");
            if (!File.Exists(dotGit)) return null;

            var line = File.ReadLines(dotGit).FirstOrDefault(l => l.StartsWith("gitdir:", StringComparison.Ordinal));
            if (line is null) return null;

            var gitDir     = Path.GetFullPath(line["gitdir:".Length..].Trim(), worktree);
            var commonFile = Path.Join(gitDir, "commondir");
            return File.Exists(commonFile)
                ? Path.GetFullPath(File.ReadAllText(commonFile).Trim(), gitDir)
                : gitDir;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return null;
        }
    }
}
