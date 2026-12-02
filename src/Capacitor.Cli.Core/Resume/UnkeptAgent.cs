namespace Capacitor.Cli.Core.Resume;

/// <summary>An agent a keep-agents stop ended instead of keeping, and why.</summary>
public sealed record UnkeptAgent(string AgentId, string? Title, string Reason);
