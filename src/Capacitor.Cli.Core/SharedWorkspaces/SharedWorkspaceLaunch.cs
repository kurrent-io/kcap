namespace Capacitor.Cli.Core.SharedWorkspaces;

/// <summary>Run the agent in the group's shared worktree: writable, and never removed by this agent's exit.
/// <see cref="WorkspaceId"/> is the group id. Sent only to a daemon advertising <c>DaemonCapabilities.SharedWorkspace</c>, never with a borrowed launch.</summary>
public readonly record struct SharedWorkspaceLaunch(string WorkspaceId, string Path);
