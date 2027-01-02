using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Harness.Antigravity;

/// <summary>What an Antigravity agent reaches of kcap from inside its per-launch home, on either route.</summary>
internal static class AntigravityHostedKcap {
    /// <summary>A hosted agent gets kcap's own servers ahead of the caller's. A launch with no kcap to run them gets
    /// only the caller's. A hosted PR review's <c>kcap-review</c> is bound to its PR.</summary>
    internal static IReadOnlyList<AcpMcpServerSpec> McpServers(RuntimeStartContext ctx) =>
        string.IsNullOrWhiteSpace(ctx.CapacitorPath)
            ? ctx.McpServers ?? []
            : AcpPrReviewMcp.AddTo([.. AcpInteractiveKcapMcp.Build(ctx, HarnessId.Antigravity.VendorId, old: []), .. ctx.McpServers ?? []],
                ctx, ctx.LaunchIdentity ?? LaunchIdentity.ForLaunch(aliasResultChannel: false));

    /// <summary>
    /// A reviewer's config root is inside its home, which holds no token. A hosted agent reads the operator's config
    /// and daemons directories, so its MCP servers and the <c>kcap</c> it runs are signed in and find the daemon;
    /// <c>KCAP_SKIP</c> then keeps a kcap hook the repository installs from recording the session this runtime records.
    /// </summary>
    internal static void ApplyRoots(IDictionary<string, string?> env, DaemonConfig config, bool reviewFlow, string home) {
        if (reviewFlow) {
            env[ConfigRoot.ConfigDirEnvVar] = ConfigRoot.UnderHome(home).Directory;
            return;
        }

        env[ConfigRoot.ConfigDirEnvVar]   = config.ConfigRoot.Directory;
        env[DaemonStore.DaemonsDirEnvVar] = config.Store.Directory;
        env[HostedAgent.SkipVar]          = "1";
    }
}
