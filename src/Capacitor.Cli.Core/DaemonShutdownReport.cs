namespace Capacitor.Cli.Core;

/// <summary>A daemon is shutting down: the first thing it says, before it stops or keeps any agent. Sent only by a daemon
/// that advertises <see cref="DaemonCapabilities.ShutdownNotice"/>.</summary>
/// <param name="Reason">Why it is going: <c>stop</c>, <c>restart</c> or <c>shutdown</c>.</param>
/// <param name="KeepAgents">The next start resumes its agents on their sessions.</param>
public readonly record struct DaemonShutdownReport(string Reason, bool KeepAgents);
