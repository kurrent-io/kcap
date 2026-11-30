namespace Capacitor.Cli.Core.ContextLog;

/// <summary>The daemon's answer to a <see cref="SeedAgentHistoryCommand"/>; <see cref="Outcome"/> is a <see cref="SeedAgentHistoryOutcomes"/> token.</summary>
public readonly record struct SeedAgentHistoryResponse(string Outcome, int InjectedCount, string? Reason);
