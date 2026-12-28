namespace Capacitor.Cli.Daemon.Services;

/// <summary>The body of <c>POST /attach</c>: the mod's session, its Claude process as <c>pid:start time</c>, after a
/// session change the agent that process attached as before, and what the mod does besides taking text, from
/// <see cref="Capacitor.Cli.Core.AttachedAgentControls"/>.</summary>
internal sealed record SteeringAttachRequest(string? SessionId, string? ProcessKey, string? ReplacesAgentId, string[]? Controls = null);
