using Capacitor.Cli.Core.Harness.Claude;

namespace Capacitor.Cli.Daemon.Harness.Claude;

/// <summary>
/// Re-asserts a launch's workspace trust while its Claude starts. A Claude started moments earlier rewrites the shared
/// config from the copy it read at its own start, dropping an entry written since; the new Claude then opens on the
/// trust dialog, which no hosted launch answers.
/// </summary>
internal sealed class ClaudeTrustGuard(TimeProvider time, Action<Exception, string>? onFailure = null) {
    /// <summary>Claude reads its trust within its first seconds; a rewrite after this is no longer its startup's.</summary>
    public static readonly TimeSpan Window   = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);

    readonly Lock _lock = new();
    readonly List<(string Worktree, ClaudePaths Paths, long Since)> _held = [];
    ITimer? _timer;

    public int HeldCount { get { lock (_lock) return _held.Count; } }

    public void Hold(string worktree, ClaudePaths paths) {
        lock (_lock) {
            _held.Add((worktree, paths, time.GetTimestamp()));
            _timer ??= time.CreateTimer(_ => Tick(), null, Interval, Interval);
        }
    }

    void Tick() {
        List<(string Worktree, ClaudePaths Paths, long Since)> live;
        lock (_lock) {
            _held.RemoveAll(h => time.GetElapsedTime(h.Since) > Window);
            if (_held.Count == 0) {
                _timer?.Dispose();
                _timer = null;
                return;
            }
            live = [.. _held];
        }

        // Writes only when the entry is missing, so a held worktree costs a read per tick.
        foreach (var (worktree, paths, _) in live) {
            try {
                ClaudeLauncher.TrustWorktreeInClaudeConfig(worktree, paths);
            } catch (Exception ex) {
                onFailure?.Invoke(ex, worktree);
            }
        }
    }
}
