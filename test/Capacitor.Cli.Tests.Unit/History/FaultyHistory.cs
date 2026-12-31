using Capacitor.Cli.Core.History;

namespace Capacitor.Cli.Tests.Unit.History;

/// <summary>A store whose commits fail when a test says so: before they reach it, as with a full disk, or after they
/// landed, so that the writer does not learn it. Or one that is handed something other than what the recorder saved.</summary>
sealed class FaultyHistory(ISessionHistory store) : ISessionHistory, IDisposable {
    public Func<HistoryCommit, HistoryException?> Before { get; set; } = _ => null;

    /// <summary>What reaches the store in the commit's place.</summary>
    public Func<HistoryCommit, HistoryCommit> Saving { get; set; } = commit => commit;

    public Func<HistoryCommit, HistoryException?> After  { get; set; } = _ => null;

    /// <summary>Fails a recorder's look at what the store holds of it.</summary>
    public Func<HistoryException?> Reloading { get; set; } = () => null;

    public async Task<HistoryCommitResult> CommitAsync(HistorySource source, HistoryCommit commit, Func<bool> mayCommit, CancellationToken ct) {
        if (Before(commit) is { } refused) throw refused;

        var result = await store.CommitAsync(source, Saving(commit), mayCommit, ct);

        return After(commit) is { } lost ? throw lost : result;
    }

    public Task<SourceCheckpoint?> OpenAsync(HistorySource source, Func<bool> mayOpen, CancellationToken ct) => store.OpenAsync(source, mayOpen, ct);

    public Task<SourceCheckpoint?> ReloadAsync(HistorySource source, int generation, CancellationToken ct) =>
        Reloading() is { } refused ? Task.FromException<SourceCheckpoint?>(refused) : store.ReloadAsync(source, generation, ct);

    public IAsyncEnumerable<RecordedEvent> ReadAsync(string sessionId, int fromPosition, CancellationToken ct) => store.ReadAsync(sessionId, fromPosition, ct);

    public IAsyncEnumerable<InputRange> ReadRangesAsync(string sessionId, CancellationToken ct) => store.ReadRangesAsync(sessionId, ct);

    public Task<bool> DisableAsync(string sessionId, CancellationToken ct) => store.DisableAsync(sessionId, ct);

    public void Dispose() => (store as IDisposable)?.Dispose();
}
