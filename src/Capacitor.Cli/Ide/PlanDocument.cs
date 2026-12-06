namespace Capacitor.Cli.Ide;

/// <param name="Kind"><c>plan</c>, <c>spec</c> or <c>design</c>.</param>
/// <param name="Path">Relative to the repository root.</param>
internal sealed record PlanDocument(string DocumentKey, string Kind, string Path);
