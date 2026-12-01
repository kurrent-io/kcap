using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Daemon.Services.SharedWorkspaces;

/// <summary>Where a host agent's work lives, for adopting it as a shared workspace.</summary>
internal interface IHostAgentWorktrees {
    (string Path, WorkLocation Work)? LiveWorktreeOf(string agentId);

    /// <summary>The worktree a resumable host that is not live would resume in.</summary>
    (string Path, WorkLocation Work)? LedgerWorktreeOf(string agentId);

    /// <summary>Whether an agent that is not ending runs in <paramref name="path"/>, or has a ledger entry that would resume there.</summary>
    bool NamesWorktree(string path);

    /// <summary>Whether the agent runs or may resume; true while a ledger cannot be read.</summary>
    bool MayStillRun(string agentId);
}
