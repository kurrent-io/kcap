using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

sealed class SpyHostedAgentLauncher(string vendor, string cliPath) : IHostedAgentLauncher {
    public string Vendor             { get; }       = vendor;
    public string CliPath            { get; }       = cliPath;
    public bool   SupportsUnattended { get; init; } = true;
    public bool   SupportsResume     { get; init; }

    public int        PrepareCalls   { get; private set; }
    public int        BuildArgsCalls { get; private set; }
    public int        CleanupCalls   { get; private set; }
    public Exception? PrepareThrow   { get; init; }

    public LauncherContext? LastContext { get; private set; }

    /// <summary>The session a local launch reports running under, as a vendor that pins one does.</summary>
    public string? PassthroughSessionId { get; init; }

    public string? PassthroughPermissionMode { get; init; }

    /// <summary>Runs inside <see cref="Prepare"/>, after the launch wrote its pre-start ledger entry and
    /// before the PTY spawns.</summary>
    public Action<LauncherContext>? OnPrepare { get; set; }

    public bool IsAvailable() => true;

    /// <summary>The context claims for a CLI version; unset, none.</summary>
    public Func<string?, IReadOnlyList<string>>? ContextClaimsFor { get; init; }

    public IReadOnlyList<string> ContextCapabilities(string? cliVersion) => ContextClaimsFor?.Invoke(cliVersion) ?? [];

    public void Prepare(LauncherContext ctx) {
        PrepareCalls++;
        LastContext = ctx;
        OnPrepare?.Invoke(ctx);

        if (PrepareThrow is not null) throw PrepareThrow;
    }

    public LaunchArgs BuildArgs(LauncherContext ctx) {
        BuildArgsCalls++;

        return new LaunchArgs(Args: [], McpConfigPath: null);
    }

    public LaunchArgs BuildPassthrough(LauncherContext ctx, IReadOnlyList<string> userArgs) {
        BuildArgsCalls++;

        return new LaunchArgs(Args: [.. userArgs], McpConfigPath: null, PassthroughSessionId, PassthroughPermissionMode);
    }

    public void Cleanup(AgentInstance agent) {
        CleanupCalls++;
        Unlink(agent);
    }

    public int KeepingTreeLinkCleanups { get; private set; }
    public int TreeLinkCleanups        { get; private set; }

    public void CleanupKeepingTreeLinks(AgentInstance agent) => KeepingTreeLinkCleanups++;

    public void CleanupTreeLinks(AgentInstance agent) {
        TreeLinkCleanups++;
        Unlink(agent);
    }

    readonly HashSet<string> _unlinked = new(StringComparer.Ordinal);

    /// <summary>Whether the tree's project link is gone, under Claude's rule: only an agent in a tree the daemon created
    /// removes the link, never one running in a directory it does not own.</summary>
    public bool Unlinked(string tree) {
        lock (_unlinked) return _unlinked.Contains(tree);
    }

    void Unlink(AgentInstance agent) {
        if (agent.Work is WorkLocation.BorrowedCwd or WorkLocation.InPlace or WorkLocation.Shared) return;

        lock (_unlinked) _unlinked.Add(agent.Worktree.Path);
    }
}
