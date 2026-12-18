using System.Text.Json;
using Capacitor.Cli.Core.Setup;

namespace Capacitor.Cli.Core.Harness.Kiro;

/// <summary>
/// The Kiro engine Kiro Crew ships, which speaks ACP on stdio without <c>kiro-cli</c>: a Node and the server
/// script it runs. Its folder is named by version and replaced when Crew updates, so a path is good for one launch.
/// </summary>
public sealed record KiroCrewEngine(string Version, string Folder, string NodePath, string ServerPath) {
    static readonly BinaryProbe Launchable = BinaryProbe.Searching(null);

    /// <summary>The newest engine on this machine that can run, or null.</summary>
    public static KiroCrewEngine? Find(KiroCrewPaths crew, DesktopAppProbe apps) =>
        Roots(crew, apps).SelectMany(Folders).Select(Read).OfType<KiroCrewEngine>().MaxBy(engine => Number(engine.Version));

    /// <summary>Every directory Crew keeps its version folders in.</summary>
    static IEnumerable<string> Roots(KiroCrewPaths crew, DesktopAppProbe apps) => [
        .. apps.Directories(Path.Combine("KiroCrew.app", "Contents", "Resources", "backend-dist", "kas")), // macOS app
        .. apps.Directories(Path.Combine("KiroCrew", "resources", "backend-dist", "kas")),                 // Windows app
        .. OperatingSystem.IsLinux() ? ["/opt/KiroCrew/resources/backend-dist/kas"] : (string[])[],        // Linux app
        Path.Combine(crew.Root, "engines", "kas"),                                                         // downloaded by Crew
        // Headless Crew's Python environment; once it has updated, the link names the one in use.
        .. PackagedEngines(crew.Root + "-venv"),
        .. PackagedEngines(crew.Root + "-venv-current"),
    ];

    static IEnumerable<string> PackagedEngines(string venv) =>
        Subdirectories(Path.Combine(venv, "lib"), "python3*").Select(python => Path.Combine(python, "site-packages", "kiro_crew", "_kas_engine"));

    /// <summary>Crew unpacks a download beside the others under a dot name, then renames it.</summary>
    static IEnumerable<string> Folders(string root) =>
        Subdirectories(root, "*").Where(folder => !Path.GetFileName(folder).StartsWith('.'));

    static string[] Subdirectories(string path, string pattern) {
        try {
            return Directory.Exists(path) ? Directory.GetDirectories(path, pattern) : [];
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return [];
        }
    }

    /// <summary>The engine in this folder, or null when it holds none that can run.</summary>
    public static KiroCrewEngine? Read(string folder) {
        try {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "install.json")));

            return doc.RootElement.Str("version") is { Length: > 0 } version
                && Inside(folder, doc.RootElement.Str("node_bin")) is { } nodeBin && Launchable.Resolve(nodeBin) is { } node
                && Inside(folder, doc.RootElement.Str("acp_server")) is { } server && File.Exists(server)
                ? new(version, folder, node, server)
                : null;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException) {
            return null;
        }
    }

    /// <summary>The full path of an entry the manifest names, or null when it leaves the engine's folder.</summary>
    static string? Inside(string folder, string? entry) {
        if (string.IsNullOrEmpty(entry)) return null;

        var root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, entry));

        return full.StartsWith(root, StringComparison.Ordinal) ? full : null;
    }

    /// <summary>The engine's own version, ahead of the Node version its folder name adds.</summary>
    static Version Number(string version) =>
        System.Version.TryParse(version.Split('-')[0], out var number) ? number : new();
}
