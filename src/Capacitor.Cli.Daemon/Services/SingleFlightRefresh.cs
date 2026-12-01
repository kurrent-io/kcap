namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// Runs a refresh at most once at a time, off the caller's stack, coalescing every request that
/// arrives while one is in flight into exactly ONE further pass.
///
/// <para><b>Serialised, because completion order is not request order.</b> A slow pass started early
/// (a probe timing out on a loaded host) would otherwise finish last and overwrite the snapshot a
/// later, successful pass published.</para>
///
/// <para><b>A discarded task is not an asynchronous boundary.</b> <c>_ = SomethingAsync()</c> still
/// runs the method's synchronous prefix on the caller's stack, up to its first incomplete await. The
/// refresh delegate computes capabilities synchronously (it shells out to probe CLI versions) before
/// awaiting anything, so <see cref="Trigger"/> is deliberately NOT async and schedules the work
/// itself — the caller cannot inherit it.</para>
///
/// <para>A burst of N requests must not queue N refreshes: a request arriving mid-flight sets a rerun
/// flag, so the in-flight pass loops exactly once more and publishes a computation made after that
/// request.</para>
/// </summary>
internal sealed class SingleFlightRefresh {
    // A flag, not a SemaphoreSlim: the gate is only ever try-entered, never waited on.
    int  _passRunning;
    int  _rerunRequested;
    Task _current = Task.CompletedTask;

    /// <summary>Requests a refresh and returns IMMEDIATELY — always, whether or not this call won
    /// the gate. Returns void rather than a Task on purpose: a task here would carry two
    /// incompatible meanings (the winner would observe the pass, a coalesced caller would observe
    /// only that it was recorded), and a future caller awaiting it would get a guarantee that does
    /// not hold. Nothing may block on a self-heal.</summary>
    public void Trigger(Func<Task> refresh, Action<Exception>? onError = null) {
        // Recorded before the try-enter. Set only after a failed one, a pass releasing the gate in
        // between would find no request on its last check and leave this one unserved.
        Interlocked.Exchange(ref _rerunRequested, 1);

        if (Interlocked.CompareExchange(ref _passRunning, 1, 0) != 0) return;

        // Won the gate — hand the work to the pool so the delegate's synchronous prefix never runs
        // on the caller's stack. The gate is released inside the run, not here.
        Volatile.Write(ref _current, Task.Run(() => RunHoldingGateAsync(refresh, onError)));
    }

    /// <summary>Test seam: the most recently scheduled pass, for awaiting quiescence. Not part of
    /// the production contract — production never observes a refresh.</summary>
    internal Task Current => Volatile.Read(ref _current);

    async Task RunHoldingGateAsync(Func<Task> refresh, Action<Exception>? onError) {
        while (true) {
            try {
                do {
                    // Cleared BEFORE the work, so a request arriving during it sets the flag again and
                    // earns another pass. Clearing after would swallow it.
                    Interlocked.Exchange(ref _rerunRequested, 0);

                    try {
                        await refresh().ConfigureAwait(false);
                    } catch (Exception ex) {
                        // A refresh is a self-heal; a failure must never become a second, different
                        // error for whatever triggered it.
                        onError?.Invoke(ex);
                    }
                } while (Interlocked.CompareExchange(ref _rerunRequested, 0, 1) == 1);
            } finally {
                // A full fence, not a volatile write: the flag read below must not move ahead of the
                // release, or this pass and a Trigger failing its try-enter could both miss the request.
                Interlocked.Exchange(ref _passRunning, 0);
            }

            // A request that landed between the loop's last check and the release found the gate
            // held, so it is this pass's to serve. A Trigger that has since won the gate serves it
            // itself.
            if (Volatile.Read(ref _rerunRequested) == 0) return;
            if (Interlocked.CompareExchange(ref _passRunning, 1, 0) != 0) return;
        }
    }
}
