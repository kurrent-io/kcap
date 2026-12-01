namespace Capacitor.Cli.Core.GroupChats;

/// <summary>The daemon's answer to a <see cref="SetAgentPostureCommand"/>; <see cref="Outcome"/> is an <see cref="AgentPostureOutcomes"/> token.</summary>
public readonly record struct AgentPostureResponse(string Outcome, string? Reason);
