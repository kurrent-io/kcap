namespace Capacitor.Cli.Core.ContextLog;

/// <summary>An agent's <c>read_log</c> call, forwarded by its daemon. <see cref="From"/> and <see cref="To"/> are decimal log positions.</summary>
public readonly record struct ContextLogReadRequest(string AgentId, string? From, string? To, ContextLogFilter? Filter);
