namespace Capacitor.Cli.Core.ContextLog;

/// <summary>The body <c>kcap mcp context</c> posts to its bridge for a <c>post_reply</c> call; the bridge adds the agent id
/// from its own grant. Both members are required; they are nullable only so a missing one reads as absent.</summary>
public readonly record struct ContextPostReplyBody(Guid? TurnId, string? Text);
