namespace Capacitor.Cli.Core.RepoEvidence;

/// <param name="UnconfirmedAt">Set when the transcript claims the create but its output does not confirm it: the
/// time of that claim. Such a PR links only if GitHub created it just before then.</param>
public sealed record CreatedPullRequest(string Owner, string RepoName, int Number, string Url, DateTimeOffset? UnconfirmedAt = null);
