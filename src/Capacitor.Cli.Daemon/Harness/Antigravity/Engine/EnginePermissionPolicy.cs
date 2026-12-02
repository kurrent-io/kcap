namespace Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

/// <summary>How the runtime answers the engine's permission prompts. Rules use the reviewer allow-list's syntax,
/// <c>action(target)</c>, so an MCP rule reads <c>mcp(server/tool)</c>; the set's own comparer decides a match.</summary>
/// <param name="SchemaDirectories">Directories whose <c>.json</c> files may be read: the engine keeps each MCP tool's
/// schema there and the model reads it before calling the tool.</param>
/// <param name="Home">The agent's home; a schema directory that resolves outside it is not read.</param>
internal sealed record EnginePermissionPolicy(
        bool                   AllowAll,
        IReadOnlySet<string>   AllowRules,
        IReadOnlyList<string>? SchemaDirectories = null,
        string?                Home              = null
    ) {
    const string ReadFile = "read_file";

    // Bounds symlink chains, as the OS does.
    const int MaxLinks = 40;

    /// <summary>A reviewer: its allow-list, plus the tool schemas of exactly the servers it was injected with.</summary>
    public static EnginePermissionPolicy ForReviewer(IReadOnlyList<string> allowRules, string home, IEnumerable<string> injectedServers) =>
        new(false, allowRules.ToHashSet(StringComparer.Ordinal),
            injectedServers.Where(IsSingleSegment)
                           .Select(server => Path.Combine(home, ".gemini", "antigravity-ide", "mcp", server))
                           .ToList(),
            home);

    public bool Allows(PendingPermission p) =>
        AllowAll || AllowRules.Contains($"{p.Action}({p.Target})") || p.Action == ReadFile && IsSchema(p.Target);

    /// <summary>Both sides are canonicalised when asked: the engine reports targets with symlinks resolved, and a
    /// server's directory may not exist until the engine writes it.</summary>
    bool IsSchema(string target) {
        if (SchemaDirectories is not { Count: > 0 } dirs || Home is null || !Path.IsPathFullyQualified(target)) return false;
        if (Canonical(Home) is not { } home) return false;

        var file = Canonical(target);
        if (file is null || !file.EndsWith(".json", StringComparison.Ordinal)) return false;

        var parent = Path.GetDirectoryName(file);
        var inside = Path.TrimEndingDirectorySeparator(home) + Path.DirectorySeparatorChar;

        return dirs.Any(dir => Canonical(dir) is { } d
                            && d.StartsWith(inside, StringComparison.Ordinal)
                            && string.Equals(d, parent, StringComparison.Ordinal));
    }

    static bool IsSingleSegment(string name) =>
        name.Length > 0 && name is not ("." or "..") && name.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) < 0;

    /// <summary>The physical path: each component's symlink is followed before the next one, including <c>..</c>, as
    /// the OS walks it. Null when a link cannot be read or the chain is too long.</summary>
    static string? Canonical(string path) {
        var links = 0;

        return Walk(path, ref links);
    }

    static string? Walk(string path, ref int links) {
        var root    = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root)) return null;

        var current = root;

        foreach (var part in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)) {
            if (part == ".") continue;

            if (part == "..") {
                current = Path.GetDirectoryName(current) ?? root;
                continue;
            }

            current = Path.Combine(current, part);

            string? target;

            try {
                target = new FileInfo(current).LinkTarget;
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                return null;
            }

            if (target is null) continue;
            if (++links > MaxLinks) return null;

            var resolved = Path.IsPathFullyQualified(target) ? target : Path.Combine(Path.GetDirectoryName(current) ?? root, target);
            if (Walk(resolved, ref links) is not { } walked) return null;

            current = walked;
        }

        return current;
    }
}
