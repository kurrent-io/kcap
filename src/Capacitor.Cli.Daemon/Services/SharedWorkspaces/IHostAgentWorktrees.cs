using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Daemon.Services.SharedWorkspaces;

/// <summary>Where a host agent's work lives, for adopting it as a shared workspace.</summary>
internal interface IHostAgentWorktrees {
    (string Path, WorkLocation Work)? LiveWorktreeOf(string agentId);

    /// <summary>The worktree a resumable host that is not live would resume in.</summary>
    (string Path, WorkLocation Work)? LedgerWorktreeOf(string agentId);
}
