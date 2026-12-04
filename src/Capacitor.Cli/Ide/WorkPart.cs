namespace Capacitor.Cli.Ide;

/// <param name="Mark"><c>settled</c>, <c>this_session</c> or <c>open</c>.</param>
internal sealed record WorkPart(string WorkItemId, string Title, string Mark);
