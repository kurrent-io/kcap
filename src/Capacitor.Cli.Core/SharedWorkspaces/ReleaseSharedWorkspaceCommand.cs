namespace Capacitor.Cli.Core.SharedWorkspaces;

/// <summary>Server to daemon: stop holding the group's shared worktree. Idempotent by <see cref="WorkspaceId"/>.</summary>
public readonly record struct ReleaseSharedWorkspaceCommand(string WorkspaceId, string CommandId);
