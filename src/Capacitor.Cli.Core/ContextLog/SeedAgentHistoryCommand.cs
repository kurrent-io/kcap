namespace Capacitor.Cli.Core.ContextLog;

/// <summary>Server to daemon: inject a grant's history into a running agent between turns.</summary>
public readonly record struct SeedAgentHistoryCommand(string AgentId, ContextSeedReference Seed, string CommandId);
