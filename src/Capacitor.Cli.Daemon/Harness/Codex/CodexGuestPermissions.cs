using System.Security.Cryptography;
using Capacitor.Cli.Core.Harness.Codex;

namespace Capacitor.Cli.Daemon.Harness.Codex;

/// <summary>
/// What a read-only Codex agent may read, as a Codex permissions profile: the disk outside the user's home, the
/// worktree, its repository's git store and the attachments it is given, with no network. Codex's read-only sandbox
/// otherwise reads the whole disk, and web search would let what it read leave in a URL, so search is off.
/// <para>The profile governs only when it is named: a legacy <c>sandbox</c> or <c>sandboxPolicy</c> replaces it, and a
/// resumed thread restores its own saved profile unless the request names this one. Its name is new per launch, since a
/// trusted worktree's <c>.codex/config.toml</c> merges into any profile it can name.</para>
/// </summary>
internal static class CodexGuestPermissions {
    const string ProfilePrefix = "kcap-guest-";

    /// <summary>The Codex release the profile was verified against; an older one gets the legacy read-only sandbox.</summary>
    internal const string ProfileSince = "0.173.0";

    public static string NewProfile() => ProfilePrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    /// <summary>What a guest's shell gets beyond Codex's core variables (PATH, SHELL, TMPDIR, TEMP, TMP, HOME, LANG,
    /// LC_ALL, LC_CTYPE, LOGNAME, USER): terminal, time zone and locale settings, copied as literal values.</summary>
    internal static readonly string[] ShellExtras = ["TERM", "COLORTERM", "TZ", "LANGUAGE", "LC_MESSAGES", "LC_COLLATE", "LC_NUMERIC", "LC_TIME"];

    /// <summary>Web search off, and a shell environment built up from Codex's core variables rather than filtered down:
    /// a name pattern misses secrets such as <c>DATABASE_URL</c> or <c>GITHUB_PAT</c>. No config layer can widen it, since
    /// filters and excludes only remove, <c>inherit</c> is set here, and no shell profile is sourced.</summary>
    public static IReadOnlyList<string> Restrictions(Func<string, string?> environment) {
        var extras = ShellExtras
            .Select(name => (Name: name, Value: environment(name)))
            .Where(v => !string.IsNullOrEmpty(v.Value))
            .Select(v => $"{v.Name}={CodexToml.Quote(v.Value!)}")
            .ToList();

        return [
            "-c", "web_search=\"disabled\"",
            "-c", "shell_environment_policy.inherit=\"core\"",
            "-c", "shell_environment_policy.ignore_default_excludes=false",
            "-c", "shell_environment_policy.experimental_use_profile=false",
            // A shell snapshot replays the owner's login-shell functions and aliases into every command.
            "-c", "features.shell_snapshot=false",
            "-c", "features.shell_snapshot_v2=false",
            .. extras.Count == 0 ? (string[])[] : ["-c", $"shell_environment_policy.set={{{string.Join(',', extras)}}}"],
        ];
    }

    /// <summary>The <c>-c</c> overrides selecting <paramref name="profile"/>. <paramref name="executable"/> is the codex
    /// binary as launched: Codex re-executes its native binary inside the sandbox, so that stays readable.</summary>
    public static IReadOnlyList<string> Args(
            string profile, string home, string worktree, string? executable, string? attachments, Func<string, string?> environment) {
        var read = new List<string>();
        if (executable is not null) read.AddRange(ExecutableDirectories(executable));
        if (GitCommonDirectory(worktree) is { } git) read.Add(git);
        if (attachments is not null) read.Add(attachments);

        var entries = new List<string> { $"{CodexToml.Quote(":root")}=\"read\"", $"{CodexToml.Quote(home)}=\"deny\"", $"{CodexToml.Quote(":project_roots")}=\"read\"" };
        entries.AddRange(read.Distinct(StringComparer.Ordinal).Select(path => $"{CodexToml.Quote(path)}=\"read\""));

        return [
            "-c", $"default_permissions=\"{profile}\"",
            "-c", $"permissions.{profile}.filesystem={{{string.Join(',', entries)}}}",
            "-c", $"permissions.{profile}.network.enabled=false",
            "-c", $"permissions.{profile}.workspace_roots={{}}",
            .. Restrictions(environment),
        ];
    }

    /// <summary>The directory of each link on the way from <paramref name="path"/> to the real file, and the real file's.
    /// An npm install ends at its JavaScript wrapper, which starts the native binary from its own package or a sibling
    /// platform package, so the wrapper's package scope is granted, or a pnpm store's whole directory. A volta shim is no
    /// link to the wrapper, so a volta install's native binary stays unreadable and the guest does not start.</summary>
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

        if (current.EndsWith(".js", StringComparison.Ordinal) && PackageScope(current) is { } scope) dirs.Add(scope);

        return dirs;
    }

    /// <summary>The installed package holding <paramref name="file"/>; null for a file in no <c>node_modules</c>.</summary>
    static string? PackageScope(string file) {
        for (var dir = Path.GetDirectoryName(file); dir is not null && Path.GetFileName(dir) != "node_modules"; dir = Path.GetDirectoryName(dir)) {
            if (!File.Exists(Path.Join(dir, "package.json"))) continue;

            var parent = Path.GetDirectoryName(dir);
            var owner  = parent is not null && Path.GetFileName(parent).StartsWith('@') ? parent : dir;
            if (Path.GetDirectoryName(owner) is not { } modules || Path.GetFileName(modules) != "node_modules") return null;

            // pnpm: .pnpm/<package>@<version>/node_modules/<owner>, with the platform package in a sibling of <package>.
            return Path.GetDirectoryName(Path.GetDirectoryName(modules)) is { } store && Path.GetFileName(store) == ".pnpm" ? store : owner;
        }

        return null;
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
