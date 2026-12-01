using System.Security.Cryptography;

namespace Capacitor.Cli.Daemon.Services.ContextLog;

/// <summary>The writing half of the one-shot file that hands a context bridge URL to <c>kcap mcp context</c>,
/// which reads it once and deletes it. The URL is never put in argv, an environment value or a config file; only this
/// file's path is. The owner-only directory keeps out other OS users, not sibling agents: they run as the same user
/// and can read a file whose server has not yet consumed it.</summary>
internal static class ContextBridgeFiles {
    const string DirectoryName = "context-bridge";

    const UnixFileMode OwnerOnlyDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    const UnixFileMode OwnerOnlyFile      = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Writes <paramref name="bridgeUrl"/> to a fresh, randomly named 0600 file in an owner-only directory
    /// under <paramref name="stateDirectory"/> and returns its path.</summary>
    public static string Write(string stateDirectory, string bridgeUrl) {
        var directory = Path.Combine(stateDirectory, DirectoryName);

        if (OperatingSystem.IsWindows()) {
            Directory.CreateDirectory(directory);
        } else {
            Directory.CreateDirectory(directory, OwnerOnlyDirectory);
            File.SetUnixFileMode(directory, OwnerOnlyDirectory);
        }

        var path = Path.Combine(directory, RandomNumberGenerator.GetHexString(32, lowercase: true) + ".url");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerOnlyFile;

        using (var writer = new StreamWriter(path, options)) writer.Write(bridgeUrl);

        return path;
    }

    /// <summary>Removes the file if the server has not already; never throws.</summary>
    public static void Delete(string path) {
        try {
            File.Delete(path);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // A leftover file holds only a revoked URL.
        }
    }

    /// <summary>Removes every file an earlier run left: its tokens died with it, so none can still be read.</summary>
    public static void DeleteLeftovers(string stateDirectory) =>
        DeleteFilesIn(Path.Combine(stateDirectory, DirectoryName));

    internal static void DeleteFilesIn(string directory) {
        if (!Directory.Exists(directory)) return;

        foreach (var file in Directory.EnumerateFiles(directory)) Delete(file);
    }
}
