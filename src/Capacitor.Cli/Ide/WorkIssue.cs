namespace Capacitor.Cli.Ide;

/// <param name="Key">Display text only: issues of two repositories can share it. <paramref name="Kind"/>,
/// <paramref name="Provider"/> and <paramref name="Value"/> together are the issue's key.</param>
/// <param name="IsSeed">The server's mark on the issue the work item is keyed on, which its title may already name.</param>
internal sealed record WorkIssue(string Key, string Title, string? Url, string Kind, string Provider, string Value, bool IsSeed);
