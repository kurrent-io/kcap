using Capacitor.Client;

namespace Capacitor.Tests.Helpers;

/// Serves each read as a whole-session snapshot, so a reconciler test states what the stream holds now.
public sealed class SnapshotInterruptSource(Func<string, Task<SessionDetailFetch>> read) : ISessionInterruptSource {
    int _forgets;
    public int Forgets => Volatile.Read(ref _forgets);

    public async Task<SessionInterruptsFetch> ReadAsync(string sessionId, CancellationToken ct) {
        var fetch = await read(sessionId).ConfigureAwait(false);
        return fetch.Detail is { } detail ? new(InterruptReconciliation.FromDetail(detail)) : new(null, fetch.NotFound);
    }

    public void Forget() => Interlocked.Increment(ref _forgets);

    public void Dispose() { }
}
