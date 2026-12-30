using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Services;

/// Reaps envelope journals kcap owns: older than the retention and with no PID record under the
/// same name. Runs once after the startup orphan reap (which removes a prior epoch's records) and
/// then every 24 hours. Never throws — a sweep fault must not block the daemon's connect.
internal sealed class TranscriptJournalSweep(
        string                          stateDir,
        TimeProvider                    time,
        ILogger<TranscriptJournalSweep> logger,
        JournalPathLocks?               locks  = null,
        // A runtime that spawns one child per turn (Antigravity) has no PID record BETWEEN turns —
        // that gap alone must never look like "no live owner" to a 30-day-old idle session, or the
        // sweep deletes the journal and the runtime's next append latches the writer off.
        Func<string, bool>?             isLive = null) : BackgroundService {
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    public static readonly TimeSpan Interval  = TimeSpan.FromHours(24);

    readonly JournalPathLocks _locks = locks ?? JournalPathLocks.Shared;
    int _running;
    int _started;
    int _finished;

    public int SweepsStarted => Volatile.Read(ref _started);

    /// Rises only after the single-flight flag is released, so a caller that waits on it can drive
    /// the next tick without it being skipped.
    public int SweepsCompleted => Volatile.Read(ref _finished);

    protected override async Task ExecuteAsync(CancellationToken ct) {
        using var timer = new PeriodicTimer(Interval, time);
        try {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) await RunOnceAsync(ct).ConfigureAwait(false);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public async Task RunOnceAsync(CancellationToken ct) {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return;
        Interlocked.Increment(ref _started);
        try {
            var dir = Path.Combine(stateDir, "transcripts");
            if (!Directory.Exists(dir)) return;
            var cutoff = time.GetUtcNow() - Retention;
            foreach (var path in Directory.EnumerateFiles(dir, "*.jsonl")) {
                ct.ThrowIfCancellationRequested();
                await TrySweepAsync(path, cutoff, ct).ConfigureAwait(false);
            }

            foreach (var path in Directory.EnumerateFiles(dir, "*.jsonl.*.tmp")) {
                ct.ThrowIfCancellationRequested();
                await TrySweepCopyAsync(path, ct).ConfigureAwait(false);
            }

            var sessions = Path.Combine(dir, "sessions");
            if (Directory.Exists(sessions))
                foreach (var path in Directory.EnumerateFiles(sessions)) {
                    ct.ThrowIfCancellationRequested();
                    TrySweepSessionName(path, cutoff);
                }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        } catch (Exception ex) {
            logger.LogWarning(ex, "Transcript journal sweep: enumeration failed");
        } finally {
            Interlocked.Exchange(ref _running, 0);
            Interlocked.Increment(ref _finished);
        }
    }

    // A journal's copy is made under that journal's lock and moved into place before it is released, so one still on
    // disk under the lock is a copy its daemon died part-way through. Its time is the copied journal's, so age says nothing.
    async Task TrySweepCopyAsync(string path, CancellationToken ct) {
        var name = Path.GetFileName(path);
        if (!IsJournalCopy(name)) return;

        try {
            using var lease = await _locks.AcquireAsync(Path.Combine(Path.GetDirectoryName(path)!, name[..70]), TranscriptJournal.LockBound, ct).ConfigureAwait(false);
            if (lease is null) return;
            File.Delete(path);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            logger.LogWarning(ex, "Transcript journal sweep: skipped {Path}", path);
        }
    }

    // <64 hex>.jsonl.<32 hex>.tmp, the only name a journal's copy is staged under.
    static bool IsJournalCopy(string name) =>
        name.Length == 107 && name[64..71] == ".jsonl." && name[103..] == ".tmp"
     && name[..64].All(char.IsAsciiHexDigitLower) && name[71..103].All(char.IsAsciiHexDigitLower);

    void TrySweepSessionName(string path, DateTimeOffset cutoff) {
        try {
            if (File.GetLastWriteTimeUtc(path) >= cutoff.UtcDateTime) return;
            // Kept while the journal it names is: a session running past the retention still resumes into it.
            if (TranscriptJournal.NamedBy(stateDir, path) is { } journal && File.Exists(journal)) return;
            File.Delete(path);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            logger.LogWarning(ex, "Transcript journal sweep: skipped {Path}", path);
        }
    }

    async Task TrySweepAsync(string path, DateTimeOffset cutoff, CancellationToken ct) {
        try {
            using var lease = await _locks.AcquireAsync(path, TranscriptJournal.LockBound, ct).ConfigureAwait(false);
            if (lease is null) return;

            // A same-id relaunch reopens the journal under this lock, so everything the delete turns
            // on is read after it is held: a check made while waiting would be about a stale file.
            if (!File.Exists(path)) return;
            if (File.GetLastWriteTimeUtc(path) >= cutoff.UtcDateTime) return;
            var stem = Path.GetFileNameWithoutExtension(path);
            if (isLive?.Invoke(stem) == true) return;
            var record = Path.Combine(stateDir, "agents", stem + ".json");
            if (File.Exists(record)) return;
            File.Delete(path);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // Shutdown ends the sweep quietly; the caller swallows it rather than logging a skip.
            throw;
        } catch (Exception ex) {
            logger.LogWarning(ex, "Transcript journal sweep: skipped {Path}", path);
        }
    }
}
