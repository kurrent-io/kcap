using Capacitor.Cli.Recording.History;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>A source the last daemon left whose history goes on here with nothing sending it: until the server has answered, or to
/// the transcript's end when no recorder is coming for it.</summary>
sealed class LocalRecovery {
    readonly CancellationTokenSource _stopping;

    /// <param name="keep">Records until its token stops it; see <see cref="LocalHistory.KeepAsync"/>.</param>
    /// <param name="ended">Called once nothing of it runs any more.</param>
    public LocalRecovery(RecordedSource source, Func<CancellationToken, Task> keep, Action<LocalRecovery> ended, CancellationToken closing) {
        Source    = source;
        _stopping = CancellationTokenSource.CreateLinkedTokenSource(closing);

        var stop = _stopping.Token;

        Running = Task.Run(async () => {
            try {
                await keep(stop);
            } finally {
                ended(this);
                _stopping.Dispose();
            }
        }, CancellationToken.None);
    }

    public RecordedSource Source { get; }

    /// <summary>Until it is over, which a commit held up by the disk can put off well past a stop.</summary>
    public Task Running { get; }

    public async Task StopAsync() {
        try {
            await _stopping.CancelAsync();
        } catch (ObjectDisposedException) {
            // It ended first.
        }

        await Running;
    }
}
