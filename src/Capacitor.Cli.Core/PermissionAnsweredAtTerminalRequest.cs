namespace Capacitor.Cli.Core;

/// <summary>
/// Single-argument payload for the <c>PermissionAnsweredAtTerminal</c> hub invocation: the agent's terminal answered the
/// prompt <see cref="RequestId"/> before anyone answered it through kcap. <see cref="Behavior"/> is <c>allow</c> or
/// <c>deny</c>. Mirrors the server-side record of the same name; property names must stay in sync (snake_case on the
/// wire).
/// </summary>
public readonly record struct PermissionAnsweredAtTerminalRequest(string SessionId, string RequestId, string Behavior);
