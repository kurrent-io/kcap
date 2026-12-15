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

/// <param name="AgentId">The agent's id, as the agents stream names it.</param>
/// <param name="Text">What to send, as a message typed into the agent.</param>
internal sealed record SendAgentParams(string? AgentId, string? Text);

/// <param name="AgentId">The agent's id, as the agents stream names it.</param>
internal sealed record CancelTurnParams(string? AgentId);

/// <param name="AgentId">The agent's id, as the agents stream names it.</param>
internal sealed record CompactAgentParams(string? AgentId);

/// <param name="Outcome"><c>stopped</c>; <c>requested</c> where the server takes a stop on to the daemon running the
/// agent, or a turn's cancel was sent: on this machine, the key was written to the daemon's attach, not yet seen by the
/// terminal; through the server, the server took the press. Neither says whether the turn ended; <c>dismissed</c>;
/// <c>renamed</c>; <c>delivered</c> where this machine's daemon typed a message in; <c>accepted</c> where the server took
/// it for delivery, after which the message's state in the agent's queue says what became of it; <c>held</c> where the
/// server holds it for the owner's approval; <c>stopped</c> for a message that ends the agent, such as its quit command;
/// <c>compacting</c> where this machine's daemon started compacting the agent's context. A word the server answers that is
/// none of these is passed on as it came.</param>
/// <param name="Title">The title the session now shows, after a rename.</param>
/// <param name="DispatchId">A held message's id.</param>
internal sealed record AgentControlResult(string Outcome, string? Title = null, Guid? DispatchId = null);

/// <param name="Code">Why: <c>agent_not_found</c>, <c>not_listed</c> while a launch has no lane listing it yet,
/// <c>not_running</c>, <c>running</c>, <c>protected</c> (a quit command sent to a review or a flow participant
/// included), <c>ending</c> for a local agent that finished and that
/// the daemon drops itself, <c>not_dismissable</c>, <c>declined</c>, <c>denied</c>, <c>question_pending</c> where the
/// agent waits on a question the viewer may not answer, <c>dropped</c> where the server took nothing because the agent
/// takes no typed input, <c>prompt_open</c> where a compaction met a question, permission prompt or terminal dialog,
/// <c>compaction_running</c>, <c>unsupported</c> for an agent or a daemon that does not take
/// it, <c>read_only</c> where the daemon attaches to the agent's terminal read-only, <c>too_large</c>, <c>queue_full</c>,
/// <c>not_connected</c>, <c>daemon_unreachable</c>, <c>failed</c>, <c>unconfirmed</c> for a send, a cancel or a rename
/// whose reply was lost, a key press whose write did not complete, or a rename that met a title service error, any of which may have applied, or a rename's refusal
/// from the daemon or the server
/// (<c>no_session</c>, <c>private_agent</c>, <c>identity_mismatch</c>, <c>not_owned</c>, <c>not_found</c>,
/// <c>unauthenticated</c>, <c>transport</c> where the server could not be reached, <c>refused</c>).</param>
/// <param name="Reason">The daemon's or the server's own words.</param>
internal sealed record ControlRefusal(string Code, string? Reason);
