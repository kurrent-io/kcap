namespace Capacitor.Cli.Core.SharedWorkspaces;

/// <summary>Server to daemon: make the host agent's worktree the group's shared worktree. Idempotent by <see cref="WorkspaceId"/>.</summary>
public readonly record struct AdoptSharedWorkspaceCommand(string WorkspaceId, string HostAgentId, string CommandId);
