namespace Capacitor.Cli.Core.ContextLog;

/// <summary>The rendered answer to a log read; <see cref="NextFrom"/> continues a truncated one.</summary>
/// <param name="Outcome">A <see cref="ContextLogReadOutcomes"/> token.</param>
public readonly record struct ContextLogReadResponse(string Outcome, string Text, string? NextFrom, string Through, bool Truncated);
