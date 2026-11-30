namespace Capacitor.Cli.Core.SharedWorkspaces;

/// <summary>The daemon's answer to an adopt or release; <see cref="Outcome"/> is a <see cref="SharedWorkspaceOutcomes"/> token.
/// <see cref="Path"/> is set when held; <see cref="Reason"/> carries a refusal code.</summary>
public readonly record struct SharedWorkspaceResponse(string Outcome, string? Path, string? Reason);
