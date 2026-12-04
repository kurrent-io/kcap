namespace Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

internal interface ILanguageServerProcess : IAsyncDisposable {
    int Pid { get; }

    bool HasExited { get; }

    int? ExitCode { get; }

    string LogTail(int maxBytes);

    /// <summary>Kills the engine's whole process tree.</summary>
    Task TerminateAsync(TimeSpan? timeout = null);
}
