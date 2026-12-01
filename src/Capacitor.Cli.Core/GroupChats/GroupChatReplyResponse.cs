namespace Capacitor.Cli.Core.GroupChats;

/// <summary>The server's answer to a <see cref="GroupChatReplyRequest"/>; <see cref="Outcome"/> is a <see cref="GroupChatReplyOutcomes"/> token.</summary>
public readonly record struct GroupChatReplyResponse(string Outcome, string? Detail);
