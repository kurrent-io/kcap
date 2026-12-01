using System.Collections.Concurrent;

namespace Capacitor.Cli.Daemon.Services.SharedWorkspaces;

/// <summary>One launch at a time per shared tree, each holding its turn until its session is found. A gate per tree,
/// never one for all: launches into different trees never wait on each other.</summary>
internal sealed class SharedTreeLaunchGate {
    readonly ConcurrentDictionary<string, SemaphoreSlim> _trees = new(StringComparer.Ordinal);

    /// <summary>The turn, released by disposing it; null when the previous turn outlasted <paramref name="bound"/>.</summary>
    public async Task<IDisposable?> EnterAsync(string path, TimeSpan bound, TimeProvider time, CancellationToken ct) {
        var tree = _trees.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));

        using var timeout = new CancellationTokenSource(bound, time);
        using var linked  = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try {
            await tree.WaitAsync(linked.Token).ConfigureAwait(false);
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            return null;
        }

        return new Turn(tree);
    }

    sealed class Turn(SemaphoreSlim tree) : IDisposable {
        int _released;

        public void Dispose() {
            if (Interlocked.Exchange(ref _released, 1) == 0) tree.Release();
        }
    }
}
