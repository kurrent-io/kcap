using Capacitor.Cli.Core.LocalIpc;

namespace Capacitor.Cli.Ide;

/// <param name="AgentId">The agent's id, as the agents stream names it.</param>
internal sealed record AgentCommandsParams(string? AgentId);

/// <summary>Names where an agent would start, as <c>agents/start</c> takes it.</summary>
internal sealed record PrepareCommandsParams(string? Runner, bool? Local, string? Repository, string? Vendor, string? AccountId);

/// <param name="Commands">The skills and commands a message to the agent can name, in the order its coding tool lists
/// them. Empty with a reason when they are not known; with <c>probe_failed</c>, those the agent listed before the coding
/// tool failed to answer.</param>
/// <param name="Reason">Why they are not known: <c>not_reported</c> where nothing has listed them, which a tool that
/// lists none stays at, <c>probe_failed</c> where the coding tool could not be asked, <c>account_unavailable</c>,
/// <c>folder_refused</c> for a repository the daemon would not start in, <c>unknown_agent</c>, <c>daemon_unreachable</c>,
/// <c>daemon_outdated</c> or <c>server_outdated</c>.</param>
internal sealed record AgentCommandsResult(AgentCommand[] Commands, string? Reason = null) {
    public static AgentCommandsResult From(CommandsQueryReplyDto reply) => new(
        [.. reply.Commands.Select(command => new AgentCommand(command.Name, command.Description, command.ArgumentHint, command.BuiltIn))],
        reply.Reason ?? (reply.Commands.Length > 0 ? null : AgentLookupIpc.NotReported));
}

/// <param name="Name">What a message's <c>command</c> piece takes.</param>
/// <param name="ArgumentHint">What to write after it.</param>
/// <param name="BuiltIn">Whether it is the tool's own command, which runs only at the start of a message; a skill runs
/// anywhere in one. Absent where it is not known.</param>
internal sealed record AgentCommand(string Name, string? Description, string? ArgumentHint, bool? BuiltIn);
