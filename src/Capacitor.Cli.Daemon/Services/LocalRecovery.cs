namespace Capacitor.Cli.Daemon.Services;

/// <summary>A source the last daemon left whose history goes on here while the server has not answered.</summary>
sealed record LocalRecovery(RecordedSource Source, CancellationTokenSource Stopping, Task Running) {
    public async Task StopAsync() {
        await Stopping.CancelAsync();
        await Running;
        Stopping.Dispose();
    }
}
