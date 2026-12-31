using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.History;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.Transcripts;
using Capacitor.Cli.Recording.Capture;

namespace Capacitor.Cli.Recording.History;

/// <summary>
/// Keeps one source's history on this machine as its transcript grows, with or without a server. Each step reads a bounded
/// run of lines past the cursor, redacts and projects them, and commits the events with the continuation after them. What
/// it knows of the source is what the store last confirmed: after a commit that failed, or whose outcome it did not learn,
/// it drops what it holds and reads the checkpoint again.
///
/// <para>Anything that stops it leaves the cursor at the last commit, is reported with the line it stands at, and is tried
/// again later. Another writer taking the source, or the session being disabled, ends it.</para>
/// </summary>
/// <param name="stampers">Told when nothing more will ever be kept, so that sending stops waiting for it.</param>
/// <param name="mayRecord">Whether the source is still this process's to record.</param>
sealed class HistoryRecorder(
        RecordingSource recording, LocalHistory local, SharedRowStamper stampers, TimeProvider time, CapacitorServer server, TimeProvider redactionClock,
        Action<string> log, Func<bool> mayRecord) {
    static readonly TimeSpan Poll            = TimeSpan.FromSeconds(1);
    static readonly TimeSpan FirstRetryGap   = TimeSpan.FromSeconds(1);
    static readonly TimeSpan LongestRetryGap = TimeSpan.FromMinutes(1);

    // How long the last line may take to be finished, and how often the wait looks.
    static readonly TimeSpan LastLineWait  = TimeSpan.FromSeconds(1);
    static readonly TimeSpan LastLineCheck = TimeSpan.FromMilliseconds(100);

    readonly HistorySource _source = HistorySource.Of(recording.Vendor, recording.SessionId, recording.AgentId);

    readonly HeldLineRedaction _held = new(
        new HeldLineStore(local.HeldLine(HistorySource.Of(recording.Vendor, recording.SessionId, recording.AgentId)), recording.SessionId, recording.AgentId),
        time, redactionClock, BestEffort(log));

    readonly Action<string> _log = BestEffort(log);

    string             _path = recording.TranscriptPath;
    HistoryIdentity?   _owner;
    ISessionHistory?   _history;
    SourceCheckpoint?  _checkpoint;
    HistoryProjection? _projection;
    int?               _generation;

    // The first line history does not hold, as the store last said, for a report made while that is in doubt.
    int? _line;

    // The transcript ends in a line still being written.
    bool _partial;

    // A line that could not be projected or stored: the lines ahead of it are committed without it first.
    int? _stopBefore;

    // Whether the report whoever asks this machine reads says what Blocked does. Not at first: the source's last recorder
    // can have left one.
    bool _reported;

    TimeSpan       _retryGap = FirstRetryGap;
    DateTimeOffset _retryAt;

    /// <summary>How the transcript is read, which a test narrows or counts.</summary>
    public SourceReader Reader { get; init; } = new();

    /// <summary>Nothing more will be recorded from here.</summary>
    public bool Ended { get; private set; }

    public HistoryBlock? Blocked { get; private set; }

    public SourceCheckpoint? Checkpoint => _checkpoint;

    /// <summary>Whether a source gets local history. A session <c>kcap disable</c> would refuse by its id gets none, because
    /// nobody could take its copy back.</summary>
    public static bool Supports(RecordingSource source) => HistoryProjection.Supports(source.Vendor) && SessionIds.TryFileName(source.SessionId, out _);

    /// <summary>Records until stopped. Never throws.</summary>
    public async Task RunAsync(CancellationToken stop) {
        try {
            while (!stop.IsCancellationRequested && !Ended) {
                if (time.GetUtcNow() >= _retryAt) {
                    while (await StepAsync(final: false, stop).ConfigureAwait(false)) { }
                }

                await Task.Delay(Poll, time, stop).ConfigureAwait(false);
            }
        } catch (OperationCanceledException) when (stop.IsCancellationRequested) {
        } finally {
            ReleaseIfDisabled();
        }
    }

    /// <summary>Records what the transcript holds now, including a last line without its newline. Never throws.</summary>
    /// <param name="ct">For a caller that cannot wait: what is left is read by the next recorder of the source.</param>
    public async Task FinishAsync(CancellationToken ct) {
        try {
            var started = time.GetTimestamp();

            do {
                while (await StepAsync(final: false, ct).ConfigureAwait(false)) { }
                if (!_partial || Ended || Blocked is not null) break;

                await Task.Delay(LastLineCheck, time, ct).ConfigureAwait(false);
            } while (time.GetElapsedTime(started) < LastLineWait);

            while (await StepAsync(final: true, ct).ConfigureAwait(false)) { }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        } finally {
            ReleaseIfDisabled();
        }
    }

    /// <summary>The line it holds can have been written down behind the session's deletion, and nothing deletes it again.</summary>
    /// <returns>Whether a person disabled the session.</returns>
    bool ReleaseIfDisabled() {
        var forGood = DisabledSessions.IsDisabledByPerson(recording.SessionId, server.Config);
        if (forGood) _held.ReleaseBelow(int.MaxValue);

        return forGood;
    }

    /// <summary>Records to the end of a transcript nothing writes any more, trying again for as long as something is in the
    /// way. Never throws.</summary>
    /// <returns>Whether nothing is left to record here; false when stopped first.</returns>
    public async Task<bool> RunToEndAsync(CancellationToken stop) {
        try {
            while (true) {
                if (time.GetUtcNow() >= _retryAt) {
                    await FinishAsync(stop).ConfigureAwait(false);
                    stop.ThrowIfCancellationRequested();

                    // A transcript that is gone does not come back.
                    if (Ended || Blocked is null or { Reason: HistoryBlockReason.SourceChanged }) return true;
                }

                await Task.Delay(Poll, time, stop).ConfigureAwait(false);
            }
        } catch (OperationCanceledException) when (stop.IsCancellationRequested) {
            return false;
        }
    }

    /// <summary>Records the next run of lines.</summary>
    /// <returns>Whether there is more to read at once.</returns>
    public async Task<bool> StepAsync(bool final, CancellationToken ct) {
        try {
            return await RecordAsync(final, ct).ConfigureAwait(false);
        } catch (HistoryException e) {
            await BlockAsync(e.Reason, e.Message).ConfigureAwait(false);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            Forget();

            throw;
        } catch (Exception e) {
            // The type alone: what a parser says can quote the line.
            await BlockAsync(HistoryBlockReason.ProjectionFailed, e.GetType().Name).ConfigureAwait(false);
        }

        return false;
    }

    async Task<bool> RecordAsync(bool final, CancellationToken ct) {
        if (Ended) return false;

        ct.ThrowIfCancellationRequested();

        if (!IsOurs()) return await EndAsync(NotOurs).ConfigureAwait(false);

        if (_history is null) local.NoteWhereabouts(_source);

        if (_checkpoint is { } at && !final && Unchanged(at.Cursor)) return false;

        if (await local.IdentityAsync().ConfigureAwait(false) is not { } identity) throw new HistoryException(HistoryBlockReason.SignedOut, "Nobody is signed in to this profile, or its machine credential is incomplete");

        if (_owner is null) {
            if (!local.Binds(_source, identity)) throw new HistoryException(HistoryBlockReason.OtherIdentity, "The session is recorded for another identity");

            _history = local.Store(identity);
            _owner   = identity;
        } else if (_owner.Key != identity.Key) {
            throw new HistoryException(HistoryBlockReason.OtherIdentity, "Someone else is signed in to this profile now");
        }

        if (_checkpoint is null) {
            _checkpoint = _generation is { } mine
                ? await _history!.ReloadAsync(_source, mine, ct).ConfigureAwait(false)
                : await _history!.OpenAsync(_source, IsOurs, ct).ConfigureAwait(false);

            if (_checkpoint is null) return await EndAsync("another recorder took the source, or the session was disabled").ConfigureAwait(false);

            _generation = _checkpoint.Generation;
            _line       = _checkpoint.Cursor.NextLine;
            _projection = null;
            stampers.Keeping.Acknowledged(_checkpoint.Cursor.NextLine - 1);
        }

        FollowMoved();

        var chunk = await Reader.ReadAsync(_path, _checkpoint.Cursor, final, ct).ConfigureAwait(false);
        _partial = chunk.Partial;

        if (chunk.IsEmpty) {
            // Everything readable is recorded, whatever was in the way before.
            if (_stopBefore is null) await UnblockAsync().ConfigureAwait(false);

            return false;
        }

        // The chunk was read past the cursor, so the bytes before it are known to be the ones recorded.
        _projection ??= HistoryProjection.Restore(_source, _checkpoint) ?? await RebuildAsync(_checkpoint.Cursor, ct).ConfigureAwait(false);

        var lines = chunk.Lines;

        if (_stopBefore is { } bad) {
            lines = [.. lines.TakeWhile(line => line.Number < bad)];

            // It is the next line, so it gets another try.
            if (lines.Count == 0) {
                _stopBefore = null;
                lines       = chunk.Lines;
            }
        }

        var captured = _held.Capture([.. lines.Select(line => line.Text)], [.. lines.Select(line => line.Number)],
            (reason, count) => _log($"Local history lost {count} line(s): {CaptureLossMarker.ReasonName(reason)}"));

        if (captured.Consumed == 0 && lines.Count > 0)
            return await HoldAsync(HistoryBlockReason.RedactionHeld, "Redacting the line takes longer than allowed so far").ConfigureAwait(false);

        // A stamp kept is kept for good.
        if (!stampers.Keeping.IsReady) return await HoldUnplacedAsync().ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        // All of that can take a while, and placing a line's sender is not undone.
        if (!IsOurs()) return await EndAsync(NotOurs).ConfigureAwait(false);

        if (Project(lines, captured) is not { } events) return true;

        // Placing them can be what the disk refused, and after a restart the answer could be another.
        if (!stampers.Keeping.IsReady) {
            Forget();

            return await HoldUnplacedAsync().ConfigureAwait(false);
        }

        var commit = new HistoryCommit(_checkpoint, chunk.After(captured.Consumed), _projection.StateVersion, _projection.Save(), events);

        if (!await CommitAsync(commit, lines, ct).ConfigureAwait(false)) return !Ended;

        if (captured.Consumed < lines.Count) return await HoldAsync(HistoryBlockReason.RedactionHeld, "Redacting the line takes longer than allowed so far").ConfigureAwait(false);

        // With a bad line still ahead the recorder is as blocked as it was.
        if (_stopBefore is null) await UnblockAsync().ConfigureAwait(false);

        return chunk.More || captured.Consumed < chunk.Lines.Count;
    }

    /// <summary>The projection as it stands at <paramref name="end"/>, from the lines before it, for a state saved by a kcap
    /// that kept it differently. What those lines produce is recorded already, and so is who sent them.</summary>
    async Task<HistoryProjection> RebuildAsync(SourceCursor end, CancellationToken ct) {
        _log($"Local history reads {end.NextLine} line(s) again: another version of kcap saved how to continue");

        var projection = new HistoryProjection(_source);
        var receivedAt = time.GetUtcNow();

        for (var at = SourceCursor.Start; at.Offset < end.Offset;) {
            // Final, because the last line recorded may still have no newline.
            var chunk = await Reader.ReadAsync(_path, at, final: true, ct).ConfigureAwait(false);
            if (chunk.IsEmpty) throw Changed();

            foreach (var line in chunk.Lines.TakeWhile(line => line.Start < end.Offset)) {
                ct.ThrowIfCancellationRequested();
                if (line.Number >= end.NextLine) throw Changed();

                var captured = TranscriptCapture.EncodeRecorded(line.Text, redactionClock);

                // Its marker would leave the state without what the line says.
                if (captured.Loss is { } loss && loss.IsTransient())
                    throw new HistoryException(HistoryBlockReason.RedactionHeld, $"Redacting line {line.Number} again takes longer than allowed so far");

                projection.Project(captured.Line, line.Number, receivedAt, () => null);
            }

            at = chunk.After(chunk.Lines.Count);
        }

        return projection;

        static HistoryException Changed() => new(HistoryBlockReason.SourceChanged, "The transcript is not the one recorded: its lines are no longer where they were");
    }

    Task<bool> HoldUnplacedAsync() =>
        HoldAsync(HistoryBlockReason.StorageUnavailable, "What says who sent the messages can't be read or written now");

    /// <summary>Null when a line could not be projected and the ones ahead of it have to be committed first.</summary>
    List<CanonicalBatchEvent>? Project(IReadOnlyList<SourceLine> lines, CapturedLines captured) {
        List<CanonicalBatchEvent> events = [];
        var receivedAt = time.GetUtcNow();

        for (var i = 0; i < captured.Consumed; i++) {
            var line = lines[i];

            try {
                // The stamper compares the line as written with what was sent, which redaction can change.
                events.AddRange(_projection!.Project(captured.Lines[i], line.Number, receivedAt, () => stampers.Keeping.StampFor(line.Number, line.Text)));
            } catch (Exception e) when (e is not HistoryException) {
                Forget();
                if (i == 0) throw;

                _stopBefore = line.Number;

                return null;
            }
        }

        return events;
    }

    /// <returns>False when nothing was committed.</returns>
    async Task<bool> CommitAsync(HistoryCommit commit, IReadOnlyList<SourceLine> lines, CancellationToken ct) {
        while (true) {
            HistoryCommitResult result;

            try {
                result = await _history!.CommitAsync(_source, commit, IsOurs, ct).ConfigureAwait(false);
            } catch {
                Forget();

                throw;
            }

            switch (result.Outcome) {
                case HistoryCommitOutcome.Committed:
                    _checkpoint = result.Checkpoint!;
                    _line       = _checkpoint.Cursor.NextLine;
                    _held.ReleaseBelow(_checkpoint.Cursor.NextLine);
                    stampers.Keeping.Acknowledged(_checkpoint.Cursor.NextLine - 1);

                    return true;

                case HistoryCommitOutcome.DispatchSpent:
                    // Another line has the message's credit, so nothing says who sent this one.
                    commit = commit with {
                        Events = [.. commit.Events.Select(e => e.Stamp?.DispatchId is not null && result.Spent!.Contains(e.EventId) ? e with { Stamp = Unplaced } : e)],
                    };

                    continue;

                case HistoryCommitOutcome.Conflict when result.Line > lines[0].Number:
                    Forget();
                    _stopBefore = result.Line;

                    return false;

                case HistoryCommitOutcome.Conflict:
                    Forget();

                    throw new HistoryException(HistoryBlockReason.EventConflict, $"Line {result.Line} repeats a recorded event with other content");

                default:
                    await EndAsync(result.Outcome == HistoryCommitOutcome.Disabled ? "the session was disabled" : NotOurs).ConfigureAwait(false);

                    return false;
            }
        }
    }

    static readonly CanonicalBatchStamp Unplaced = new(null, null, Local: false, Unplaced: true);

    /// <summary>The store is all that is certain now. Opening it again would take the source back from whoever has it, so
    /// the generation stays.</summary>
    void Forget() {
        _checkpoint = null;
        _projection = null;
    }

    // Claude files a session's transcript under its working directory, which can change while it runs.
    void FollowMoved() {
        if (_source.Vendor != "claude" || File.Exists(_path) || ClaudeTranscriptMove.Find(_path) is not { } found) return;

        _log($"Local history follows the transcript to {found}");
        _path = found;
    }

    /// <summary>One stat, for a poll of a quiet transcript.</summary>
    bool Unchanged(SourceCursor cursor) {
        try {
            return Blocked is null && _reported && new FileInfo(_path) is { Exists: true } file && file.Length == cursor.Offset;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    const string NotOurs = "the source is no longer this recorder's, or the session was disabled";

    bool IsOurs() => mayRecord() && !IsDisabled();

    /// <summary>As <see cref="IsOurs"/>, and no other recorder has opened the source since. Null when the store cannot say,
    /// which is often what the report is about.</summary>
    async Task<bool?> OwnsReportAsync() {
        if (!IsOurs()) return false;
        if (_generation is not { } mine) return true;

        try {
            return await _history!.ReloadAsync(_source, mine, CancellationToken.None).ConfigureAwait(false) is not null;
        } catch (HistoryException) {
            return null;
        }
    }

    bool IsDisabled() => DisabledSessions.IsDisabled(recording.SessionId, server.Config);

    async Task<bool> EndAsync(string why) {
        Ended   = true;
        Blocked = null;
        Forget();

        // Otherwise a later recorder still has to learn who sent the lines: a hook's exclusion lasts only for its run.
        var forGood = ReleaseIfDisabled();
        if (forGood) stampers.StopKeeping();

        await local.ReportAsync(_source, _generation, () => Task.FromResult<bool?>(forGood || IsDisabled() && mayRecord()), null).ConfigureAwait(false);

        _log($"Local history ends here: {why}");

        return false;
    }

    async Task BlockAsync(HistoryBlockReason reason, string detail) {
        await HoldAsync(reason, detail).ConfigureAwait(false);
        _retryAt  = time.GetUtcNow() + _retryGap;
        _retryGap = _retryGap * 2 < LongestRetryGap ? _retryGap * 2 : LongestRetryGap;
    }

    /// <summary>Reports the block and looks again at the next poll.</summary>
    async Task<bool> HoldAsync(HistoryBlockReason reason, string detail) {
        if (Blocked?.Reason == reason && Blocked.Line == _line) {
            _reported = _reported || await local.ReportAsync(_source, _generation, OwnsReportAsync, Blocked).ConfigureAwait(false);

            return false;
        }

        Blocked = new(_source.Vendor, _source.SessionId, _source.AgentId, reason, _line, detail, _generation, time.GetUtcNow());
        _log($"Local history blocked{(_line is null ? "" : $" at line {_line}")}: {reason}. {detail}");
        _reported = await local.ReportAsync(_source, _generation, OwnsReportAsync, Blocked).ConfigureAwait(false);

        return false;
    }

    async Task UnblockAsync() {
        _retryGap = FirstRetryGap;
        _retryAt  = default;

        if (Blocked is not null) {
            Blocked   = null;
            _reported = false;
            _log("Local history continues");
        }

        _reported = _reported || await local.ReportAsync(_source, _generation, OwnsReportAsync, null).ConfigureAwait(false);
    }

    /// <summary>The log can be on the disk that filled up, and recording has to outlast that.</summary>
    static Action<string> BestEffort(Action<string> log) => message => {
        try {
            log(message);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException) { }
    };
}
