using Capacitor.Cli.Core.History;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>A store on a disk that stands still: opening a source does not come back, whatever its token says, until
/// <see cref="Release"/>.</summary>
sealed class StuckHistory(ISessionHistory store) : ISessionHistory {
    readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource _reached  = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Only the first open stands still.</summary>
    public bool FirstOnly { get; init; }

    int _opens;

    /// <summary>A recorder waits on it.</summary>
    public Task Reached => _reached.Task;

    public void Release() => _released.TrySetResult();

    public async Task<SourceCheckpoint?> OpenAsync(HistorySource source, Func<bool> mayOpen, CancellationToken ct) {
        _reached.TrySetResult();
        if (Interlocked.Increment(ref _opens) == 1 || !FirstOnly) await _released.Task;

        return await store.OpenAsync(source, mayOpen, ct);
    }

    public Task<SourceCheckpoint?> ReloadAsync(HistorySource source, int generation, CancellationToken ct) => store.ReloadAsync(source, generation, ct);

    public Task<HistoryCommitResult> CommitAsync(HistorySource source, HistoryCommit commit, Func<bool> mayCommit, CancellationToken ct) => store.CommitAsync(source, commit, mayCommit, ct);

    public IAsyncEnumerable<RecordedEvent> ReadAsync(string sessionId, int fromPosition, CancellationToken ct) => store.ReadAsync(sessionId, fromPosition, ct);

    public IAsyncEnumerable<InputRange> ReadRangesAsync(string sessionId, CancellationToken ct) => store.ReadRangesAsync(sessionId, ct);

    public Task<bool> DisableAsync(string sessionId, CancellationToken ct) => store.DisableAsync(sessionId, ct);
}
