using Capacitor.Cli.Core.ContextLog;

namespace Capacitor.Cli.Daemon.Services.ContextLog;

/// <summary>Each vendor's <see cref="HostedVendorCapabilities"/> claims, as its runtime factory declares them for its
/// installed build.</summary>
internal static class HostedVendorCapabilityMatrix {
    /// <param name="contextServerReady">The bridge is listening and the kcap binary is known; without it no vendor
    /// can be handed the reserved server.</param>
    /// <returns>Null when no vendor claims anything.</returns>
    public static Dictionary<string, string[]>? Build(
            IReadOnlyDictionary<string, IHostedAgentRuntimeFactory> available,
            IReadOnlyDictionary<string, string?> cliVersions, bool contextServerReady) {
        var matrix = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (vendor, factory) in available.OrderBy(p => p.Key, StringComparer.Ordinal)) {
            string[] claims = [
                .. factory.ContextCapabilities(cliVersions.GetValueOrDefault(vendor))
                    .Where(c => contextServerReady || c != HostedVendorCapabilities.ReservedServer),
                .. PostureClaims(factory.PostureEnforcement),
            ];
            if (claims.Length > 0) matrix[vendor] = claims;
        }

        return matrix.Count == 0 ? null : matrix;
    }

    static string[] PostureClaims(AgentPostureEnforcement enforcement) => enforcement switch {
        { EnforcesReadOnly: true, AppliesLive: true } => [HostedVendorCapabilities.AskReadOnly, HostedVendorCapabilities.PostureLive],
        { EnforcesReadOnly: true }                    => [HostedVendorCapabilities.AskReadOnly],
        _                                             => [],
    };
}
