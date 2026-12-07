namespace Capacitor.Cli.Ide;

/// <param name="Id">The server's id; absent for a task it sent without one, which only <paramref name="Ordinal"/> names.</param>
/// <param name="Status"><c>pending</c>, <c>in_progress</c>, <c>completed</c>, <c>blocked</c> or <c>skipped</c>, or a word
/// the server added since.</param>
internal sealed record PlanTask(string? Id, int Ordinal, string Title, string? Note, string Status);
