namespace Capacitor.Cli.Daemon.Services;

/// <summary>Brings the daemon's PATH up to date with the user's terminal, for discovery and child processes alike.</summary>
internal interface IAgentPathEnvironment {
    Task RefreshAsync(CancellationToken ct);
}
