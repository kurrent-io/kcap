namespace Capacitor.Cli.Core;

/// <summary>Server to daemon, hub method <c>StopAgentKeepingSession</c>: stop the agent so the server can relaunch it into the
/// same session. Sent only to a daemon advertising <see cref="DaemonCapabilities.StopKeepingSession"/>.</summary>
public readonly record struct StopAgentKeepingSessionCommand(string AgentId);
