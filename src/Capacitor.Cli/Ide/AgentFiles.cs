namespace Capacitor.Cli.Ide;

/// <param name="AgentId">The agent's id, as the agents stream names it.</param>
/// <param name="Query">What follows the mention symbol. One starting <c>/</c>, <c>./</c>, <c>../</c> or <c>~/</c> lists
/// that folder; any other ranks the repository's files by it.</param>
internal sealed record AgentFilesParams(string? AgentId, string? Query);

/// <summary>Names where an agent would start, as <c>agents/start</c> takes it.</summary>
internal sealed record PrepareFilesParams(string? Runner, bool? Local, string? Repository, string? Query);

/// <param name="Paths">At most 50, best first, each relative to the agent's folder unless the query named another; a
/// folder's ends in <c>/</c>.</param>
/// <param name="Reason">Why there are none: <c>folder_refused</c> for a folder outside the agent's, which only its owner
/// and those the owner lets send without approval can search, <c>unknown_agent</c>, <c>daemon_unreachable</c>,
/// <c>daemon_outdated</c>, <c>server_outdated</c> or <c>not_permitted</c>.</param>
internal sealed record AgentFilesResult(string[] Paths, string? Reason = null);
