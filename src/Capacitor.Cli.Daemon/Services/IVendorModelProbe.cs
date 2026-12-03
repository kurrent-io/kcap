using Capacitor.Cli.Core;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>A vendor's model list for a vendor with no list command, asked of the vendor itself.</summary>
internal interface IVendorModelProbe {
    /// <summary>Files whose change can change the list.</summary>
    IReadOnlyList<string> FingerprintPaths { get; }

    /// <summary>The models the CLI at <paramref name="cliPath"/> offers, or null when nothing is known yet.
    /// Must answer without waiting on the vendor: the daemon's startup awaits it.</summary>
    Task<IReadOnlyList<VendorModelOption>?> ProbeAsync(string cliPath, CancellationToken ct);
}
