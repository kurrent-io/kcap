namespace Capacitor.Cli.Ide;

/// <param name="Owner">With <paramref name="Repo"/> and <paramref name="Number"/>, the pull request's key.</param>
internal sealed record SessionPullRequest(string Owner, string Repo, int Number, string? Url);
