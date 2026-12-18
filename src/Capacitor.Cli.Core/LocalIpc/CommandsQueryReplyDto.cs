namespace Capacitor.Cli.Core.LocalIpc;

/// <param name="Reason">Why the list is empty, one of <see cref="AgentLookupIpc"/>'s reasons or
/// <see cref="Accounts.AccountResolution.Unavailable"/>.</param>
public sealed record CommandsQueryReplyDto(HostedAgentCommand[] Commands, string? Reason = null);
