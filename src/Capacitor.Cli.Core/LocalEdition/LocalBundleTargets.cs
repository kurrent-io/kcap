using System.Collections.Frozen;

namespace Capacitor.Cli.Core.LocalEdition;

/// <summary>
/// The runtime identifiers a local-edition bundle is built and published for, which the release workflow's local
/// bundle jobs must match: offering the edition on any other machine leads to a manifest that was never published.
/// </summary>
public static class LocalBundleTargets {
    static readonly FrozenSet<string> Rids = FrozenSet.Create(StringComparer.Ordinal, "osx-arm64", "win-x64", "linux-x64");

    public static bool Has(string rid) => Rids.Contains(rid);
}
