namespace Capacitor.Cli.Core.ContextLog;

/// <summary>A daemon asking for the next page of an agent's seed history. <see cref="Cursor"/> is a decimal log position, null for the first page.</summary>
public readonly record struct ContextSeedReadRequest(string AgentId, string GrantId, string? Cursor, int MaxItems);
