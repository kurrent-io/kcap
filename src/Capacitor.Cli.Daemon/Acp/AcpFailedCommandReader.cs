namespace Capacitor.Cli.Daemon.Acp;

/// <summary>Whether a tool call the vendor reported as completed failed all the same, for a vendor whose ACP update
/// leaves a shell command's exit code out. Runs on the connection's read loop, so it must be quick and must not throw.</summary>
internal delegate bool AcpFailedCommandReader(string sessionId, string toolCallId);
