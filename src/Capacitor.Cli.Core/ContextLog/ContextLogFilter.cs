namespace Capacitor.Cli.Core.ContextLog;

/// <summary>Narrows a log read; every part is optional and the parts combine with AND.</summary>
public readonly record struct ContextLogFilter(string[]? Authors, string[]? Kinds, string? Text);
