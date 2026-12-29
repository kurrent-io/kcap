using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Acp;

namespace Capacitor.Cli.Daemon.Acp;

/// <summary>The unattended-safe tools of one MCP server a review launch injected.</summary>
internal static class InjectedReviewTools {
    /// <summary>The server's safe tools in ordinal order, or null when <paramref name="identity"/> did not
    /// produce its name: a caller fails the launch then, rather than inject a server whose first call would
    /// wedge the round.</summary>
    internal static IReadOnlyList<string>? Find(AcpMcpServerSpec server, LaunchIdentity identity) {
        if (server.Name == identity.ResultChannelWireName)
            return [.. KcapMcpRegistry.ReservedResultChannelUnattendedSafeTools.Order(StringComparer.Ordinal)];

        if (server.Name == identity.AllowlistWireName(KcapMcpRegistry.ReviewContextServerId))
            return [KcapMcpRegistry.ReviewContextTool];

        var canonical = KcapMcpRegistry.ReviewFlowUnattendedSafeTools.Keys
            .FirstOrDefault(id => string.Equals(identity.AllowlistWireName(id), server.Name, StringComparison.Ordinal));

        return canonical is null ? null : [.. KcapMcpRegistry.ReviewFlowUnattendedSafeTools[canonical].Order(StringComparer.Ordinal)];
    }
}
