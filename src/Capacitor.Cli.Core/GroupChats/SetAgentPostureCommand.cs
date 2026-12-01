namespace Capacitor.Cli.Core.GroupChats;

/// <summary>Server to daemon: change a running agent's <see cref="AgentPostures"/> token.</summary>
public readonly record struct SetAgentPostureCommand(string AgentId, string Posture, string CommandId);
