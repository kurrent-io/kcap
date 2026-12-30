using System.Security.Cryptography;
using System.Text;

namespace Capacitor.Cli.Core.History;

/// <summary>Where local histories live under a configuration root: one owner-only directory for each identity.</summary>
public sealed class HistoryLocation(ConfigRoot config) {
    const string DatabaseName = "history.db";

    public string Root => config.Path("history");

    public string Database(HistoryIdentity identity) => Path.Combine(Root, identity.Key, DatabaseName);

    /// <summary>Where each identity's store is, or would be: see <see cref="IsThere"/>.</summary>
    /// <exception cref="UnauthorizedAccessException">They cannot be listed.</exception>
    public IReadOnlyList<string> Databases() =>
        IsThere(Root) ? [.. Directory.EnumerateDirectories(Root).Select(directory => Path.Combine(directory, DatabaseName))] : [];

    /// <summary>Whether <paramref name="path"/> exists. Unlike <see cref="File.Exists"/>, it does not call what it may not look
    /// at missing.</summary>
    /// <exception cref="UnauthorizedAccessException">It cannot be told.</exception>
    public static bool IsThere(string path) {
        try {
            File.GetAttributes(path);

            return true;
        } catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) {
            return false;
        }
    }

    /// <summary>Says which identity records <paramref name="source"/>'s session.</summary>
    public string Binding(HistorySource source) => config.Path(
        "history-bindings", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{source.Vendor}\n{source.SessionId}")))[..32]);

    /// <summary>Where a blocked source says why, outside any store, because the store may be what failed.</summary>
    public string BlockedDirectory => config.Path("history-blocked");

    /// <summary>Names each session whose deletion has begun and is not known to be over.</summary>
    public string DeletingDirectory => config.Path("history-deleting");
}
