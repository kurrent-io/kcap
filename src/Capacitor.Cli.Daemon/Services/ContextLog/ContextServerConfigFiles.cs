using System.Text.Json;

namespace Capacitor.Cli.Daemon.Services.ContextLog;

/// <summary>The per-agent MCP config a Claude launch reads the reserved context server from. It lives in an
/// owner-only directory under the state directory, never in the worktree another participant shares.</summary>
internal static class ContextServerConfigFiles {
    const string DirectoryName = "context-mcp";

    const UnixFileMode OwnerOnlyDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    const UnixFileMode OwnerOnlyFile      = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static string PathFor(string stateDirectory, string agentId) =>
        Path.Combine(stateDirectory, DirectoryName, AgentFileNames.For(agentId) + ".json");

    /// <summary>Writes <c>{"mcpServers":{"&lt;ServerId&gt;":{command,args,env}}}</c> to <see cref="ContextServerLaunch.ConfigPath"/>
    /// at 0600 and returns that path.</summary>
    public static string WriteClaude(ContextServerLaunch launch, string capacitorPath) {
        var directory = Path.GetDirectoryName(launch.ConfigPath)!;

        if (OperatingSystem.IsWindows()) {
            Directory.CreateDirectory(directory);
        } else {
            Directory.CreateDirectory(directory, OwnerOnlyDirectory);
            File.SetUnixFileMode(directory, OwnerOnlyDirectory);
        }

        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerOnlyFile;

        using (var stream = new FileStream(launch.ConfigPath, options)) {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(stream.SafeFileHandle, OwnerOnlyFile);
            using var writer = new Utf8JsonWriter(stream);
            writer.WriteStartObject();
            writer.WriteStartObject("mcpServers");
            writer.WriteStartObject(launch.ServerId);
            writer.WriteString("command", capacitorPath);
            writer.WriteStartArray("args");
            foreach (var arg in ContextServerLaunch.Args) writer.WriteStringValue(arg);
            writer.WriteEndArray();
            writer.WriteStartObject("env");
            foreach (var (name, value) in launch.Environment) writer.WriteString(name, value);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return launch.ConfigPath;
    }

    /// <summary>Removes the config if present; never throws.</summary>
    public static void Delete(ContextServerLaunch launch) {
        try {
            File.Delete(launch.ConfigPath);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // A leftover config names only a deleted file.
        }
    }

    /// <summary>Removes every config an earlier run left; each names a bridge file that run's tokens no longer open.</summary>
    public static void DeleteLeftovers(string stateDirectory) =>
        ContextBridgeFiles.DeleteFilesIn(Path.Combine(stateDirectory, DirectoryName));
}
