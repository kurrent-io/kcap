using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Core.Commands;
using Capacitor.Cli.Daemon.Acp;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>The <c>kcap-review</c> server a hosted PR review runs with on an ACP vendor, bound to the
/// launch's PR. An aliasing vendor gets it under the launch's allowlist name, so a repository cannot
/// declare a server of the same public name and have it admitted in its place.</summary>
internal static class AcpPrReviewMcp {
    internal static AcpMcpServerSpec? Build(RuntimeStartContext ctx, LaunchIdentity identity) {
        if (ctx is not { IsReview: true, IsReviewFlow: false, Review: { } review }) return null;

        if (string.IsNullOrWhiteSpace(ctx.CapacitorPath))
            throw new InvalidOperationException("pr_review_launch_context_incomplete: a hosted PR review needs a kcap path to run kcap-review.");

        var server = ReviewLaunchBuilder.McpServer(ctx.CapacitorPath, ctx.ServerUrl ?? "", review.Owner, review.Repo, review.PrNumber);

        return new AcpMcpServerSpec(
            identity.AllowlistWireName(ReviewLaunchBuilder.McpServerName),
            server.Command,
            server.Args,
            [.. server.Env.Where(e => !string.IsNullOrEmpty(e.Value)).Select(e => new AcpMcpServerEnvVar(e.Key, e.Value))]);
    }

    /// <summary><paramref name="servers"/>, with the PR-bound server in place of an unbound one of the same name
    /// when the launch is a hosted PR review.</summary>
    internal static IReadOnlyList<AcpMcpServerSpec> AddTo(IReadOnlyList<AcpMcpServerSpec> servers, RuntimeStartContext ctx, LaunchIdentity identity) =>
        Build(ctx, identity) is { } review ? [.. servers.Where(s => s.Name != review.Name), review] : servers;
}
