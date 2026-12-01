namespace Capacitor.Cli.Core.GroupChats;

/// <summary>An agent's <c>post_reply</c> call, forwarded by its daemon, which stamps <see cref="AgentId"/> from the
/// launch's context token rather than from anything the agent sent.</summary>
public readonly record struct GroupChatReplyRequest(string AgentId, Guid TurnId, string Text);
