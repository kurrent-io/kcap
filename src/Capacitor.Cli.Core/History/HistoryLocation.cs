using System.Security.Cryptography;
using System.Text;

namespace Capacitor.Cli.Core.History;

/// <summary>Where local histories live under a configuration root: one owner-only directory for each identity.</summary>
public sealed class HistoryLocation(ConfigRoot config) {
    const string DatabaseName = "history.db";

    public string Root => config.Path("history");

    public string Database(HistoryIdentity identity) => Path.Combine(Root, identity.Key, DatabaseName);

    /// <summary>Every store there is, whoever it belongs to.</summary>
    public IReadOnlyList<string> Databases() =>
        Directory.Exists(Root)
            ? [.. Directory.EnumerateDirectories(Root).Select(directory => Path.Combine(directory, DatabaseName)).Where(File.Exists)]
            : [];

    /// <summary>Says which identity records <paramref name="source"/>'s session.</summary>
    public string Binding(HistorySource source) => config.Path(
        "history-bindings", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{source.Vendor}\n{source.SessionId}")))[..32]);

    /// <summary>Where a blocked source says why, outside any store, because the store may be what failed.</summary>
    public string BlockedDirectory => config.Path("history-blocked");
}
