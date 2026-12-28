namespace Capacitor.Tests.Helpers;

/// <summary>An engine as Kiro Crew lays it out: a folder per version whose <c>install.json</c> names the Node
/// and the server script to run, relative to that folder.</summary>
public static class KiroCrewEngineTree {
    static readonly string NodeName = OperatingSystem.IsWindows() ? "node.exe" : "node";

    public const string ServerEntry = "bundle/node_modules/@kiro/agent/dist/server/acp-server.js";

    public static string NodeEntry => $"node/bin/{NodeName}";

    public static string NodePath(string engineFolder)   => Path.Combine(engineFolder, "node", "bin", NodeName);
    public static string ServerPath(string engineFolder) => Path.Combine(engineFolder, "bundle", "node_modules", "@kiro", "agent", "dist", "server", "acp-server.js");

    /// <summary>Writes <paramref name="version"/> under <paramref name="enginesRoot"/>, a path inside
    /// <paramref name="tmp"/>, and returns its folder.</summary>
    public static string Create(TempDir tmp, string enginesRoot, string version, string? installJson = null) {
        var folder = Path.Combine(enginesRoot, version);
        tmp.CreateExecutable(NodePath(folder), "");
        tmp.CreateFile(ServerPath(folder));
        tmp.CreateFile(Path.Combine(folder, "install.json"), installJson ?? InstallJson(version, NodeEntry, ServerEntry));

        return tmp.PathTo(folder);
    }

    public static string InstallJson(string version, string node, string server) =>
        $$"""{"version":"{{version}}","package":"@kiro/agent","acp_server":"{{server}}","node_bin":"{{node}}"}""";
}
