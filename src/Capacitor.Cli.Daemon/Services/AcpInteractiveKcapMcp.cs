using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>kcap's own MCP servers for an interactive ACP launch's <c>session/new</c>, on the same kcap
/// command the review-flow result channel runs. Canonical names on purpose: a vendor that injects them
/// runs each in place of its own same-named registration, which an alias would sit beside instead.</summary>
internal static class AcpInteractiveKcapMcp {
    /// <param name="old">The single-toolset servers the vendor would also start from its own config. Each is replaced under
    /// its own name, and its toolset left out of the others, or the agent would have its tools twice.</param>
    internal static IReadOnlyList<AcpMcpServerSpec> Build(RuntimeStartContext ctx, string vendor, IReadOnlyList<KcapMcpServer> old) {
        AcpMcpServerEnvVar[] env = string.IsNullOrEmpty(ctx.ServerUrl) ? [] : [new(ProfileOverrides.UrlVar, ctx.ServerUrl)];

        var apart   = old.SelectMany(s => s.Toolsets).ToHashSet();
        var servers = KcapMcpServers.ForHarness(vendor).Select(s => s.Without(apart)).Where(s => s.Toolsets.Count > 0).Concat(old);

        return [.. servers.Select(s => new AcpMcpServerSpec(s.Name, ctx.CapacitorPath, s.Args, env))];
    }
}
