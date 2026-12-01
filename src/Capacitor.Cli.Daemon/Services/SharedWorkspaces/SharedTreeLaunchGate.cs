namespace Capacitor.Cli.Daemon.Services.SharedWorkspaces;

/// <summary>One launch at a time per shared tree, each holding its turn until its session is found or a bound has
/// passed since it took the turn, whichever is first. A gate per tree, never one for all, dropped once nobody holds
/// or waits for it.</summary>
internal sealed class SharedTreeLaunchGate {
    readonly Dictionary<string, Tree> _trees = new(StringComparer.Ordinal);

    sealed class Tree : IDisposable {
        public readonly SemaphoreSlim Turn = new(1, 1);
        public int Users;

        public void Dispose() => Turn.Dispose();
    }

    internal int TreesForTest {
        get { lock (_trees) return _trees.Count; }
    }

    /// <summary>The turn, released by disposing it or by itself once <paramref name="bound"/> has passed.</summary>
    public async Task<IDisposable> EnterAsync(string path, TimeSpan bound, TimeProvider time, CancellationToken ct) {
        Tree tree;
        lock (_trees) {
            if (!_trees.TryGetValue(path, out tree!)) _trees[path] = tree = new Tree();
            tree.Users++;
        }

        try {
            await tree.Turn.WaitAsync(ct).ConfigureAwait(false);
        } catch {
            Leave(path, tree);
            throw;
        }

        return new Turn(this, path, tree, bound, time);
    }

    void Leave(string path, Tree tree) {
        lock (_trees) {
            if (--tree.Users > 0) return;
            _trees.Remove(path);
            tree.Dispose();
        }
    }

    sealed class Turn : IDisposable {
        readonly SharedTreeLaunchGate _gate;
        readonly string               _path;
        readonly Tree                 _tree;
        readonly ITimer               _expiry;
        int                           _released;

        public Turn(SharedTreeLaunchGate gate, string path, Tree tree, TimeSpan bound, TimeProvider time) {
            (_gate, _path, _tree) = (gate, path, tree);
            _expiry = time.CreateTimer(static turn => ((Turn)turn!).Release(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _expiry.Change(bound, Timeout.InfiniteTimeSpan);
        }

        public void Dispose() {
            _expiry.Dispose();
            Release();
        }

        void Release() {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            _tree.Turn.Release();
            _gate.Leave(_path, _tree);
        }
    }
}
