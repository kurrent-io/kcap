namespace Capacitor.Cli.Core.History;

/// <summary>One identity's durable history: for each session an ordered stream of immutable events, and beside it, in the
/// same transactions, each source's continuation. A store that cannot answer throws <see cref="HistoryException"/>.</summary>
public interface ISessionHistory {
    /// <summary>Takes <paramref name="source"/> for a new writer and returns where it continues. Whoever held it can commit
    /// nothing from then on.</summary>
    /// <returns>Null when the session's history was disabled.</returns>
    Task<SourceCheckpoint?> OpenAsync(HistorySource source, CancellationToken ct);

    /// <summary>The checkpoint of the writer that opened <paramref name="generation"/>, after a commit whose outcome it
    /// did not learn. Takes nothing.</summary>
    /// <returns>Null when another writer has taken the source, or the session's history was disabled.</returns>
    Task<SourceCheckpoint?> ReloadAsync(HistorySource source, int generation, CancellationToken ct);

    Task<HistoryCommitResult> CommitAsync(HistorySource source, HistoryCommit commit, CancellationToken ct);

    /// <summary>The session's events from <paramref name="fromPosition"/> on, in order. Empty for a session it has not
    /// recorded.</summary>
    IAsyncEnumerable<RecordedEvent> ReadAsync(string sessionId, int fromPosition, CancellationToken ct);

    /// <summary>The input ranges committed for the session, in commit order.</summary>
    IAsyncEnumerable<InputRange> ReadRangesAsync(string sessionId, CancellationToken ct);

    /// <summary>Deletes the session's history with all its sources, and refuses to record the session again.</summary>
    /// <returns>False when the store holds nothing of it.</returns>
    Task<bool> DisableAsync(string sessionId, CancellationToken ct);
}
