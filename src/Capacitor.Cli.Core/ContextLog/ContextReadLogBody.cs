namespace Capacitor.Cli.Core.ContextLog;

/// <summary>The body <c>kcap mcp context</c> posts to its bridge for a <c>read_log</c> call; the bridge adds the agent id from its own grant.</summary>
public readonly record struct ContextReadLogBody(string? From, string? To, ContextLogFilter? Filter);
