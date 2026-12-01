namespace Capacitor.Cli.Daemon.Services;

/// <summary>A launch failure that carries diagnostics beyond its short reason; the server hands them only to the user who launched the agent.</summary>
internal interface ILaunchFailureDetails {
    string Details { get; }
}
