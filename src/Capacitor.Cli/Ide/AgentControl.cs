namespace Capacitor.Cli.Ide;

/// <param name="AgentId">The agent's id, as the agents stream names it.</param>
/// <param name="Force">Stops a review or a flow participant, which is refused as <c>protected</c> without it.</param>
internal sealed record StopAgentParams(string? AgentId, bool? Force);

/// <param name="AgentId">The agent's id, as the agents stream names it.</param>
/// <param name="Force">Discards a review or a flow participant, which is refused as <c>protected</c> without it.</param>
internal sealed record DismissAgentParams(string? AgentId, bool? Force);

/// <param name="AgentId">The agent's id, as the agents stream names it.</param>
/// <param name="Title">The session's new title, trimmed and cut to 120 characters.</param>
internal sealed record RenameAgentParams(string? AgentId, string? Title);

/// <param name="Outcome"><c>stopped</c>, <c>requested</c> where the server takes a stop on to the daemon running the
/// agent, <c>dismissed</c> or <c>renamed</c>.</param>
/// <param name="Title">The title the session now shows, after a rename.</param>
internal sealed record AgentControlResult(string Outcome, string? Title = null);

/// <param name="Code">Why: <c>agent_not_found</c>, <c>not_listed</c> while a launch has no lane listing it yet,
/// <c>not_running</c>, <c>running</c>, <c>protected</c>, <c>ending</c> for a local agent that finished and that
/// the daemon drops itself, <c>not_dismissable</c>, <c>declined</c>, <c>denied</c>,
/// <c>not_connected</c>, <c>daemon_unreachable</c>, <c>failed</c>, <c>unconfirmed</c> for a local rename whose reply was
/// lost, which the daemon may have applied, or a rename's refusal from the daemon or the server
/// (<c>no_session</c>, <c>private_agent</c>, <c>identity_mismatch</c>, <c>not_owned</c>, <c>not_found</c>,
/// <c>unauthenticated</c>, <c>server_error</c>, <c>transport</c> where the server could not be reached, <c>refused</c>).</param>
/// <param name="Reason">The daemon's or the server's own words.</param>
internal sealed record ControlRefusal(string Code, string? Reason);
