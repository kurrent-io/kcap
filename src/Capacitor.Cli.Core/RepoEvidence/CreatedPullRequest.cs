namespace Capacitor.Cli.Core.RepoEvidence;

/// <param name="UnconfirmedAt">Set when the transcript claims the create but its output does not confirm it: the
/// time of that claim. Such a PR links only if GitHub's creation time confirms it. For one
/// <paramref name="NamedInReply"/>, when the recorder read the reply, which bounds how long its lookup is retried.</param>
/// <param name="NamedInReply">The claim is only a URL in the agent's reply, so GitHub must date the create within a
/// <c>gh pr create</c> command the session ran.</param>
public sealed record CreatedPullRequest(string Owner, string RepoName, int Number, string Url, DateTimeOffset? UnconfirmedAt = null, bool NamedInReply = false);
