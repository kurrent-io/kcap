namespace Capacitor.Cli.Daemon.Harness.Codex;

/// <summary>
/// Converts codex app-server cumulative token-usage snapshots (<c>thread/tokenUsage/updated.total</c>)
/// into per-event DELTAS. The canonical usage pipeline SUMS per-event usage, so feeding it cumulative
/// totals would double-count; and attributing a thread-cumulative total to the latest model would
/// mis-attribute everything before a <c>model/rerouted</c>. So the daemon deltas here and the caller
/// attributes each delta to the model resolved at that instant.
///
/// <para>Not thread-safe: driven from the single notification-handling path.</para>
/// </summary>
internal sealed class CodexUsageDeltaConverter {
    CodexTokenUsage? _previous;
    bool _baselineOnNext;

    /// <summary>The per-event delta for a new cumulative snapshot, or <see langword="null"/> when the
    /// snapshot was consumed as a resume baseline and nothing should be emitted.</summary>
    public CodexTokenUsage? Convert(CodexTokenUsage total) {
        if (_baselineOnNext) {
            // Exact when it is the app-server's restatement while resuming; a snapshot after the round's first request
            // would be a bounded undercount.
            _baselineOnNext = false;
            _previous       = total;
            return null;
        }

        var previous = _previous;
        _previous = total;

        if (previous is not { } prev)
            return total; // first snapshot: the baseline was zero, so the whole total is the first delta

        if (IsReset(prev, total))
            return total; // a lower/reset cumulative total is a fresh baseline — contribute total_now

        return Delta(prev, total);
    }

    /// <summary>On resume: the next snapshot, the resumed thread's cumulative total, becomes the baseline and emits
    /// nothing.</summary>
    public void BaselineOnNextNotification() => _baselineOnNext = true;

    // A cumulative counter that dropped in any component means the thread reset/rebaselined; the caller
    // then contributes the whole new total, so Delta below is only ever reached on non-decreasing input
    // and never produces a negative component.
    static bool IsReset(CodexTokenUsage prev, CodexTokenUsage now) =>
        now.InputTokens           < prev.InputTokens
     || now.CachedInputTokens     < prev.CachedInputTokens
     || now.CacheWriteInputTokens < prev.CacheWriteInputTokens
     || now.OutputTokens          < prev.OutputTokens
     || now.ReasoningOutputTokens < prev.ReasoningOutputTokens
     || now.TotalTokens           < prev.TotalTokens;

    static CodexTokenUsage Delta(CodexTokenUsage prev, CodexTokenUsage now) => new(
        InputTokens:           now.InputTokens           - prev.InputTokens,
        CachedInputTokens:     now.CachedInputTokens     - prev.CachedInputTokens,
        CacheWriteInputTokens: now.CacheWriteInputTokens - prev.CacheWriteInputTokens,
        OutputTokens:          now.OutputTokens          - prev.OutputTokens,
        ReasoningOutputTokens: now.ReasoningOutputTokens - prev.ReasoningOutputTokens,
        TotalTokens:           now.TotalTokens           - prev.TotalTokens);
}
