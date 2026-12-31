using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Commands;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.Harness.Copilot;
using Capacitor.Cli.Core.Harness.Cursor;
using Capacitor.Cli.Core.Harness.OpenCode;
using Capacitor.Cli.Core.RepoEvidence;
using Capacitor.Cli.Core.Transcripts;
using Capacitor.Cli.Recording.Capture;
using Capacitor.Cli.Recording.Harness.Antigravity;
using Capacitor.Cli.Recording.Harness.Copilot;
using Capacitor.Cli.Recording.Harness.Cursor;
using Capacitor.Cli.Recording.Harness.Kiro;
using Capacitor.Cli.Recording.History;

namespace Capacitor.Cli.Recording;

/// <summary>
/// Sends one transcript to the server as it grows. Everything it mutates is its own, because many
/// recorders can share a process, and it leaves the process itself alone: no console, signals, pid
/// file or exit code. <see cref="RunAsync"/> tails until stopped, and <see cref="FinishAsync"/> then
/// makes the final drain. Given <paramref name="claims"/>, it records only while its source's claim exists;
/// beating that claim is its host's job.
/// </summary>
public sealed class TranscriptRecorder(
        RecordingSource source, IRecorderTransport transport, IRowStamper stamper, TimeProvider time, RecorderContext context,
        RecorderClaims? claims = null) : IDisposable {
    // With local history both routes place the same rows, and each needs the answers until it has the line for good.
    readonly SharedRowStamper? _sharedStamper = context.History is not null && HistoryRecorder.Supports(source) ? new(stamper) : null;

    readonly CancellationTokenSource _historyStop = new();

    HistoryRecorder? _history;
    Task             _keeping = Task.CompletedTask;

    readonly CursorMarkers  _markers       = new(context.Server.Config, time) { FailureLog = context.Log };
    readonly WatchAckCursor _ackCursor     = new(context.Server.Config);
    readonly TranscriptSpool _spool        = new(context.Server.Config, time, context.Server.Url) { FailureLog = context.Log };
    readonly Lock           _ackCursorGate = new();
    int _ackCursorWritten = -1;

    readonly OnceLog _parseErrors          = new(context.Log);
    readonly OnceLog _kiroWarnings         = new(context.Log);
    readonly OnceLog _copilotLocalWarnings = new(context.Log);

    // Each loop over lines ticks it: a large backlog can take longer than a host's threshold before its first send, and a
    // source restarted for that resumes from the same cursor and takes as long again.
    readonly ThrottledBeat _progress = new(context.Beat, time);

    // The rewrite guard's checkpoint and pending range persist from poll to poll. Only Cursor has one.
    readonly CursorRewriteGuard? _cursorGuard = source.Vendor == "cursor" ? new(context.Server.Config, source.SessionId, time, context.Log) : null;

    // A drain and a reconnect's re-registration take turns. Both move the frontiers, and the server drops a line at or
    // below one it took, so a line sent before the server's answer would sit above the gap a rewind resends.
    readonly SemaphoreSlim _rewindGate = new(1, 1);

    readonly RecorderCanonicalRoute _canonical = new(transport, source, time, context.Log,
        ReplayCapture.AsHeld(raw => HeldLineRedaction.FirstTry(raw, context.RedactionClock), context.RedactionClock, context.Beat));

    readonly CancellationTokenSource _stop     = new();
    readonly CancellationTokenSource _titleCts = new();
    readonly CancellationTokenSource _givenUp  = new();

    long _shutdownRequestedAt;
    Exception? _registrationLost;
    int  _stopRequested;
    bool _subscribed;

    // From a registration until its server position is applied, written under the rewind gate: a rewind that failed
    // leaves the cursor above lines the server never took, and the source still registered.
    bool _rewindOwed;

    // The position a registration answered below the cursor while its rewind is owed, or -1. Written after the cursor
    // moves, so a reader that sees -1 sees the rewound cursor.
    int _owedRewindTo = -1;

    // A moved file keeps its lines, so the drain carries on from the line it had reached. A missing
    // file this recorder has never seen, at line 0, is one Claude has not written yet; the cursor
    // alone cannot tell, since it stays at 0 while lines are buffered below the threshold.
    bool _transcriptSeen;

    /// <summary>Longest single wait between beats, well inside the staleness threshold, so no wait broken into
    /// slices of this size can make a live recorder look wedged.</summary>
    public static readonly TimeSpan HeartbeatSlice = TimeSpan.FromSeconds(5);

    /// <summary>Every Nth poll, roughly once a minute, the whole file is hashed again, so a rewrite inside a
    /// region the per-poll zone checks have moved past is still caught.</summary>
    internal const int CursorFullPrefixVerifyEveryNPolls = 60;

    /// <summary>How often a transcript its agent rewrites is compared line by line below the cursor, which catches a
    /// rewrite that left the line just before it unchanged.</summary>
    internal const int RewrittenPrefixCheckEveryNPolls = 60;

    // Inside the 5s a stop request allows before the kill, and beside the drain that sends. What it leaves unread the
    // source's next recorder reads.
    static readonly TimeSpan FinalHistoryBudget = TimeSpan.FromSeconds(2);

    internal static readonly TimeSpan DrainOnceConnectBudget = TimeSpan.FromSeconds(30);

    static readonly TimeSpan DrainCompleteBudget = TimeSpan.FromSeconds(5);

    // Inside the 5s a stop request allows before the kill, so the spool append or the needs-import
    // marker is written before the process can be killed.
    static readonly TimeSpan ShutdownTailRedactionDeadline = TimeSpan.FromSeconds(4);
    static readonly TimeSpan MinShutdownTailRedaction      = TimeSpan.FromSeconds(1);

    // From the stop request, which a kill follows 5s later; the rest covers the drain-complete signal and the close.
    static readonly TimeSpan ShutdownTitleDeadline = TimeSpan.FromSeconds(4);

    // Nothing kills the recorder on any other exit; the title's own budget ends it first.
    static readonly TimeSpan UnhurriedShutdownTitleDeadline = TitleGeneration.Budget;

    /// <summary>How a poll opens the transcript; null opens the file. A test counts the bytes a poll reads through it.</summary>
    internal Func<string, FileStream>? OpenTranscript { get; init; }

    /// <summary>How long the final drain may spend projecting the lines before the cursor for a canonical route, which
    /// it rebuilds after a send that failed. A kill follows a stop request within 5s, and a 200 MB transcript replays in
    /// 6-9s, so a drain that overruns this sends raw lines and leaves the spool its time.</summary>
    internal TimeSpan FinalDrainReplayBudget { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Whether the host has given this source up for good. It reads as a lost claim, because the claim file can
    /// outlive that decision: a delete that failed leaves it in place.</summary>
    internal Func<bool>? Abandoned { get; init; }

    /// <summary>Told of a connect this recorder gave up on, on any path. It can still reach the server after the recorder
    /// has gone, and its task completes when nothing is left to land.</summary>
    internal Action<Task>? ConnectAbandoned { get; init; }

    /// <summary>The server has registered this recorder, so what it holds is the server's to resume.</summary>
    public bool Connected { get; private set; }

    public WatchState State { get; } = new() { LastActivityAt = time.GetUtcNow() };

    /// <summary>Set the moment the recorder stops, by any cause and before its loop notices, which can be long after:
    /// it may be in a call that takes no token. A host stops what it runs beside the recorder from this. A callback can
    /// run a moment after the token reads cancelled, because a server stop cancels off the transport's thread, so
    /// whatever decides how the session ended reads the token rather than rely on a callback having run.</summary>
    public CancellationToken Stopping => _stop.Token;

    /// <summary>Where the transcript is now: Claude can move it mid-session.</summary>
    public string TranscriptPath { get; private set; } = source.TranscriptPath;

    /// <summary>The transcript went idle and the recorder ended its source.</summary>
    public bool EndedIdle { get; private set; }

    /// <summary>Whether a re-registration that failed fails the run. A host retries a run, and that registers the source
    /// again; a source left unregistered has no stop path until the next reconnect, which on a connection shared by
    /// every source can be days away. A watcher has no retry around it, so it carries on to that reconnect.</summary>
    internal bool FailsOnLostRegistration { get; init; }

    /// <summary>A Copilot <c>session.shutdown</c> stayed the transcript's last line.</summary>
    public bool EndedOnCopilotShutdown { get; private set; }

    /// <summary>The claim this recorder ran under has gone. A hook took the source, and whatever recorder it started
    /// resumes from the server's cursor, so nothing more goes out from here, a final drain included.</summary>
    public bool LostClaim { get; private set; }

    /// <summary>The final drain left lines it neither sent nor spooled. They are still in the transcript, and a held
    /// line ends the drain with no failure to say so.</summary>
    public bool LeftLines { get; private set; }

    internal HeldLineRedaction HeldLine { get; } =
        new(new HeldLineStore(context.Server.Config, source.SessionId, source.AgentId), time, context.RedactionClock, context.Log);

    /// <summary>Stops the loop for a sender that will not wait long: a stop request is followed by a kill within
    /// seconds, so <see cref="FinishAsync"/> spends less on a title still being generated.</summary>
    public void RequestStop() {
        Interlocked.Exchange(ref _stopRequested, 1);
        _stop.Cancel();
    }

    /// <summary>Stops this recorder for a host that no longer waits on it, off the caller's thread: what it is in may never
    /// return. <see cref="Abandoned"/> is what refuses it the rest.</summary>
    internal void Supersede() {
        Unsubscribe();
        _givenUp.CancelOffThread();
        _stop.CancelOffThread();
        _titleCts.CancelOffThread();
    }

    public void Dispose() {
        Unsubscribe();

        // A reconnect still waiting on a connect has nothing else to end that wait, and a raiser waits for its handler.
        try {
            _stop.Cancel();
        } catch (Exception ex) when (ex is ObjectDisposedException or AggregateException) {
            // Disposed twice, or a callback failed: either way nothing here depends on it.
        }

        _stop.Dispose();

        // A title still being generated belongs to this attempt, and a retry makes its own.
        try {
            _titleCts.Cancel();
        } catch (ObjectDisposedException) {
        }

        _titleCts.Dispose();
        _givenUp.Dispose();
        _historyStop.Dispose();
        _rewindGate.Dispose();
    }

    /// <summary>Tails the transcript until <paramref name="ct"/> or the recorder itself stops it. A failure to
    /// register with the server is thrown, as is a failure of a vendor step between drains.</summary>
    public async Task RunAsync(CancellationToken ct) {
        await using var callerStop = ct.Register(static me => ((TranscriptRecorder)me!).CancelRun(), this);

        var stop    = _stop.Token;
        var agentId = source.AgentId;
        var vendor  = source.Vendor;

        // The kill grace runs from the stop request, not from the loop noticing it: an await the loop was in
        // when the request arrived has already spent some of it.
        await using var shutdownStamp = stop.Register(() => Interlocked.CompareExchange(ref _shutdownRequestedAt, time.GetTimestamp(), 0));

        // Registering replaces whichever connection holds the source, and that may be the watcher that took it.
        if (HasLostClaim()) return;

        Subscribe();

        var idleTimeout = IdleEnd.ResolveIdleWindow(vendor, isSessionWatcher: agentId is null, Environment.GetEnvironmentVariable);

        // The plugin keeps starting a session ended on idle until a recorder for it is running, which this says.
        if (vendor == "opencode" && agentId is null) OpenCodeSessionHeartbeat.ClearEnded(TranscriptPath);

        // Ahead of the connect, which waits for a server for as long as there is none.
        if (History is { } history) {
            var historyStop = _historyStop.Token;
            _keeping = Task.Run(() => history.RunAsync(historyStop), CancellationToken.None);
        }

        try {
            await TailAsync(idleTimeout, stop);
        } finally {
            // Not waited for: a commit held up by the disk would keep the final drain from the few seconds it has.
            _historyStop.CancelOffThread();

            // A source stopped before it registered may get no final drain, and its history needs no server.
            if (!Connected && stop.IsCancellationRequested) await FinishHistoryAsync(CancellationToken.None);
        }
    }

    async Task TailAsync(TimeSpan idleTimeout, CancellationToken stop) {
        var sessionId = source.SessionId;
        var agentId   = source.AgentId;
        var vendor    = source.Vendor;
        var log       = context.Log;

        await ConnectAndSeedAsync(stop);

        try {
            while (!stop.IsCancellationRequested) {
                // Every iteration, disconnected and idle ones included, so a stale heartbeat means the loop is
                // wedged, not merely quiet.
                context.Beat();

                if (HasLostClaim()) break;

                if (Volatile.Read(ref _registrationLost) is { } lost && !stop.IsCancellationRequested)
                    throw new IOException($"Re-registering failed: {lost.Message}", lost);

                // No point re-reading the file or attempting sends that will fail; the transport reconnects.
                if (!transport.IsConnected) {
                    // Freeze the idle clock: the reconnect path subtracts the outage from the idle measure.
                    State.DisconnectedSince ??= time.GetUtcNow();

                    try {
                        await Task.Delay(TimeSpan.FromSeconds(5), time, stop);
                    } catch (OperationCanceledException) {
                        break;
                    }

                    continue;
                }

                if (State.DisconnectedSince is { } since) {
                    State.AccumulatedDisconnected += time.GetUtcNow() - since;
                    State.DisconnectedSince        = null;
                }

                await context.Housekeeping.BeforeDrainAsync(State, stop);

                FollowMovedTranscript();

                // A new connection carries calls before its Reconnected reaches this recorder, and a re-registration that
                // failed waits for the next reconnect, so the loop registers before it drains rather than wait on either.
                if (RegistrationOwed) await RegisterAgainAsync();

                var drained = await DrainNewLinesGatedAsync(isFinalDrain: false, stop);

                await context.Housekeeping.AfterDrainAsync(State, TranscriptPath, drained, stop);

                // Keyed on the child's own session id for a child watcher: each Cursor hook touches its own raw
                // session id, and sessionId here is the parent's.
                var hookHeartbeatAt = vendor switch {
                    "cursor"   => WatcherHeartbeat.Read(_markers.HeartbeatPath(agentId ?? sessionId)),
                    "opencode" => WatcherHeartbeat.Read(OpenCodeSessionHeartbeat.PathFor(TranscriptPath)),
                    _          => null,
                };

                var idleClockAt = IdleEnd.ResolveCursorIdleClock(vendor, State.LastActivityAt, hookHeartbeatAt);

                if (IdleEnd.ShouldEndOnIdle(
                        vendor,
                        isSessionWatcher: agentId is null,
                        State.ThresholdReached,
                        idleClockAt,
                        time.GetUtcNow(),
                        idleTimeout,
                        // A tool awaiting its result suppresses idle-end: Codex tracks call_ids,
                        // Antigravity counts PLANNER_RESPONSE calls vs result steps, Claude tracks
                        // tool_use ids awaiting their tool_result, Copilot Local tracks toolCallIds.
                        // OpenCode's plugin keeps its heartbeat fresh while a tool runs instead.
                        toolInFlight: vendor switch {
                            "antigravity" => State.PendingAntigravityToolCalls > 0,
                            "claude"      => State.PendingClaudeToolCalls.Count > 0,
                            "copilot"     => ToolCallTracking.CopilotToolInFlight(State, time.GetUtcNow()),
                            _             => State.PendingCodexToolCalls.Count > 0,
                        },
                        disconnectedSinceActivity: State.AccumulatedDisconnected,
                        noEndSignal: vendor switch {
                            "copilot"  => State.CopilotHostMissing || CopilotPaths.IsVsCodeLocalTranscript(TranscriptPath),
                            "opencode" => hookHeartbeatAt is not null,
                            _          => false,
                        })) {
                    log($"{vendor} transcript idle for >{idleTimeout.TotalMinutes:F0}m; ending session (idle_timeout)");
                    EndedIdle = true;

                    if (vendor == "opencode") OpenCodeSessionHeartbeat.MarkEnded(TranscriptPath, time.GetUtcNow());
                    _stop.Cancel();

                    break;
                }

                if (CopilotShutdown.CopilotShutdownSettled(State.CopilotShutdownSeenAt, time.GetUtcNow())) {
                    log($"session.shutdown still the transcript's last line after {CopilotShutdown.CopilotShutdownGrace.TotalSeconds:0}s; ending session (session_shutdown)");
                    EndedOnCopilotShutdown = true;
                    _stop.Cancel();

                    break;
                }

                try {
                    await Task.Delay(TimeSpan.FromSeconds(1), time, stop);
                } catch (OperationCanceledException) {
                    break;
                }
            }
        } catch (OperationCanceledException) {
        }
    }

    /// <summary>Registers, then makes the final drain, without tailing. For a source whose run never connected: the
    /// server's cursor says what is left, and what cannot be sent is spooled as <see cref="FinishAsync"/> does.
    /// Registering gets <see cref="DrainOnceConnectBudget"/>, then throws <see cref="TimeoutException"/>, because a
    /// transport that retries until it connects would otherwise park the drain with nothing spooled or marked.</summary>
    /// <param name="ct">As for <see cref="FinishAsync"/>, and it cuts the connect too, which then throws: with no cursor
    /// from the server there is nothing to spool, so the caller marks the source for import.</param>
    public async Task DrainOnceAsync(CancellationToken ct) {
        if (HasLostClaim()) return;

        await BesideHistoryAsync(async () => {
            Subscribe();
            await ConnectAndSeedAsync(ct, DrainOnceConnectBudget);
            await FinishSendingAsync(ct);
        }, ct);
    }

    /// <summary>Makes the final drain, whatever stopped the loop, and tells the server it is done. Lines it could
    /// not deliver go to the spool, because the process may exit right after.</summary>
    /// <param name="ct">For a caller out of time, never to end a drain early: it cuts what waits on the server or on a
    /// title, a hung send above all, and never the spool, which takes what the cut sends left.</param>
    public Task FinishAsync(CancellationToken ct) => BesideHistoryAsync(() => FinishSendingAsync(ct), ct);

    /// <summary>Records the last of the source's history while <paramref name="send"/> runs, and whether or not it succeeds.</summary>
    async Task BesideHistoryAsync(Func<Task> send, CancellationToken ct) {
        var history = FinishHistoryAsync(ct);

        try {
            await send();
        } finally {
            await history;
        }
    }

    async Task FinishHistoryAsync(CancellationToken ct) {
        if (History is not { } local) return;

        using var budget = new CancellationTokenSource(FinalHistoryBudget, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        var       stop   = either.Token;

        try {
            await Task.Run(async () => {
                await _keeping;
                await local.FinishAsync(stop);
            }, CancellationToken.None).WaitAsync(FinalHistoryBudget, time, CancellationToken.None);
        } catch (TimeoutException) {
            // The budget's own timer may not have run yet, and once disposed it never does.
            budget.CancelOffThread();
            context.Log("Local history did not finish in time; its next recorder continues from its last commit");
        }
    }

    async Task FinishSendingAsync(CancellationToken ct) {
        // A stop can end the loop before a tick saw the claim go.
        if (HasLostClaim()) {
            Unsubscribe();

            return;
        }

        var agentId = source.AgentId;
        var vendor  = source.Vendor;
        var log     = context.Log;

        var shutdownStarted = Volatile.Read(ref _shutdownRequestedAt) is var requestedAt and not 0 ? requestedAt : time.GetTimestamp();

        // A held line stops the buffer short of the threshold however long the session is, so it
        // must not read as a short session whose lines are dropped.
        if (agentId is null && !State.ThresholdReached && HeldLine.Held is not null) {
            State.ThresholdReached = true;
            State.BufferedLines.Clear();
            State.BufferedLineNumbers.Clear();
        }

        FollowMovedTranscript();

        if (State.LinesProcessed == 0) TranscriptPath = context.Housekeeping.ResolveTranscript(TranscriptPath);
        var copiedSourceComplete = await context.Housekeeping.RefreshFinalTranscriptAsync(TranscriptPath, ct);

        // The turn may have landed after the last poll, so the unsent lines are read again here.
        if (agentId is null && !State.ThresholdReached
         && TranscriptLineText.UnsentLinesHoldRealTurn(TranscriptPath, State.LineMap?.ToFile(State.LinesProcessed) ?? State.LinesProcessed, vendor, _parseErrors)) {
            log("Session ended below the buffering threshold with a real turn; draining it");
            State.ThresholdReached = true;
            State.BufferedLines.Clear();
            State.BufferedLineNumbers.Clear();

            if (State is { InitialTitleSent: false, FirstUserText: not null }) {
                State.InitialTitleSent = true;
                _                      = SendInitialTitleAsync(source.SessionId, TruncateForTitle(State.FirstUserText, 80));
            }
        }

        if (agentId is null && !State.ThresholdReached) {
            if (copiedSourceComplete is false) {
                LeftLines = true;
                MarkForImport(_spool, "shutdown before first complete turn: Grok transcript refresh was incomplete");
            }
            // No turn means no lines to send. The session still ends, through its host or the vendor's own end hook.
            log($"Session ended with no real turn ({State.BufferedLines.Count} line(s) buffered); not sending its lines");
        } else {
            log("Draining remaining lines...");

            // Give the writer up to 2s to finish its last record. That is best-effort: the drain below re-decides
            // completeness on the exact bytes it consumes, so a line that resumed growing is still held.
            var lastLineComplete = copiedSourceComplete ?? await TranscriptReader.WaitForFinalLineCompletionAsync(TranscriptPath, time, ct: ct);
            FollowMovedTranscript();

            IReadOnlyList<string> finalDrained = [];

            try {
                finalDrained = await DrainNewLinesGatedAsync(isFinalDrain: true, ct);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                // Cut off behind a reconnect's re-registration. The spool below takes the lines.
            }

            // Whatever comes next outlives this recorder: a spooled tail replays, and a mark asks for an import.
            if (HasLostClaim()) {
                Unsubscribe();

                return;
            }

            // A drain cut off before its read can't say, and the tail spool below leaves such a line out.
            if (State.FinalDrainHeldIncompleteLine || copiedSourceComplete is false || (ct.IsCancellationRequested && !lastLineComplete)) {
                // Keyed on the session even for a subagent: the spool and `kcap import` work at session level.
                log("Final transcript line still incomplete at consume time; held back and flagging needs-import");
                LeftLines = true;
                MarkForImport(_spool, "shutdown final drain: last transcript line never completed (no newline, unparseable)");
            }

            // The cursor only moves past lines the server confirmed, and a failed send can leave the connection
            // up, so this runs whatever the connection state: a cheap no-op when nothing is undelivered. It is the
            // last chance to act before the process exits, and spooling keeps the tail for a later drain to replay.
            // A rewind still owed leaves lines the server never took below the cursor. An import resumes after the
            // server's highest line, so only the spool can carry them, ahead of the tail.
            FollowMovedTranscript();
            var owedRewindTo = Volatile.Read(ref _owedRewindTo);
            var spoolFrom    = owedRewindTo >= 0 ? Math.Min(owedRewindTo, State.LinesProcessed) : State.LinesProcessed;
            var spooled      = await SpoolUndeliveredTranscriptTailAsync(
                _spool, spoolFrom, State.Commits, CancellationToken.None,
                ShutdownTailRedactionDeadline - time.GetElapsedTime(shutdownStarted), State.LineOffsets, State.LineMap);

            LeftLines |= spooled is not (null or TranscriptSpool.AppendResult.Appended);

            // Usage lines are not in the transcript, so the tail spool cannot carry them; an import rebuilds them.
            if (State.CopilotLocalUsage is { } usage && (usage.StagedRequests.Count > 0 || usage.StagedCredits.Count > 0)) {
                log("VS Code chat log usage not delivered by the final drain; flagging needs-import");
                LeftLines = true;
                MarkForImport(_spool, "shutdown final drain: VS Code chat log usage was not delivered");
            }

            try {
                await context.Housekeeping.AfterFinalDrainAsync(State, finalDrained, shutdownStarted, ct);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                log("Final housekeeping cut off");
            }
        }

        // The generated title goes out over this connection, so it is waited for before the close.
        if (State is { PendingTitle: { } pendingTitle, TitleGenerated: false }) {
            // Read once: a connection reconnecting now can be back by the hand-off check, too late for a title that failed.
            var connected = transport.IsConnected;
            var settled   = pendingTitle.IsCompleted;
            if (!settled) {
                var titleBudget = ShutdownTitleBudget(connected, Volatile.Read(ref _stopRequested) == 1, time.GetElapsedTime(shutdownStarted));
                log($"Waiting up to {Math.Max(0, titleBudget.TotalSeconds):F1}s for the generated title before closing the connection");

                settled = await AwaitPendingTitleAsync(pendingTitle, titleBudget, time, context.Beat, ct);
                if (!settled) await _titleCts.CancelAsync();
            }

            // The hand-off below starts a process that posts the title by itself.
            if (HasLostClaim()) {
                Unsubscribe();

                return;
            }

            // A kill follows a stop request within seconds and a title takes longer, and a closed connection cannot
            // carry one at all, so another process finishes it over HTTP, as it does one that never reached the server.
            if (!State.TitleGenerated && (Volatile.Read(ref _stopRequested) == 1 || ct.IsCancellationRequested || !connected || !transport.IsConnected)) {
                log($"Generated title {(settled ? "not sent" : "not ready")} before shutdown; handing it to a title generator");
                context.Housekeeping.HandOffTitle(TranscriptPath);
            } else if (!settled) {
                log("Generated title not ready before shutdown; abandoning it");
            }
        }

        // A drain given up on can wake past the checks above, and a session below the threshold never reaches them. Its
        // drain complete would release a stop the server holds for whichever recorder has the source now.
        if (HasLostClaim()) {
            Unsubscribe();

            return;
        }

        // A fresh token: the run's is already cancelled, and the server has to hear this to release a stop
        // waiting on the drain.
        try {
            if (transport.IsConnected) {
                using var budget          = new CancellationTokenSource(DrainCompleteBudget, time);
                using var drainCompleteCts = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
                await transport.DrainCompleteAsync(source, drainCompleteCts.Token);
                log("Drain complete signaled to server");
            }
        } catch (Exception ex) {
            log($"Failed to signal drain complete: {ex.Message}");
        }

        Unsubscribe();
    }

    /// <summary>Deletes the published ack count. Call it once the recorder is done, so the count can't outlive it.</summary>
    public void RetireAckCursor() {
        if (source.AgentId is null && source.Vendor == "codex") _ackCursor.Delete(source.SessionId);
    }

    /// <summary>The Codex hook declares only the turns the server acknowledged, so the root recorder publishes its
    /// count whenever it moves, rewinds included. Reconnect and drain both publish, so the count is read and
    /// written under one lock: a count read earlier can never land after a newer one.</summary>
    internal void PublishAckedLines(WatchState state) {
        if (source.AgentId is not null || source.Vendor != "codex" || Abandoned?.Invoke() == true) return;

        lock (_ackCursorGate) {
            var count = state.LinesProcessed;
            if (count == _ackCursorWritten) return;
            if (_ackCursor.Write(source.SessionId, count)) _ackCursorWritten = count;
        }
    }

    /// <summary>Registers with the server and rebuilds what the lines before its cursor fed. Shared by the tailing
    /// run and the single drain, so both start from the same state.</summary>
    async Task ConnectAndSeedAsync(CancellationToken stop, TimeSpan? connectBudget = null) {
        var sessionId = source.SessionId;
        var agentId   = source.AgentId;
        var vendor    = source.Vendor;
        var log       = context.Log;

        State.TitleCancellation = _titleCts.Token;

        // These vendors stream from the first line, and their session watchers are eligible for the
        // idle ceiling from the start, which requires the threshold. A no-op for child watchers.
        if (SkipsThresholdBuffering(vendor)) State.ThresholdReached = true;
        State.StartedAt = time.GetUtcNow();

        await context.Housekeeping.PrepareAsync(State, stop);

        // Preparation runs git and gh, so the connect gets a host's whole threshold to itself.
        context.Beat();

        log($"Watching {TranscriptPath} for session {sessionId}" + (agentId is not null ? $" agent {agentId}" : ""));

        State.LinesProcessed = await ConnectAsync(stop, connectBudget);
        Connected            = true;
        // Lines the server already holds were flushed by an earlier watcher, so the tail is never held back.
        if (State.LinesProcessed > 0) State.ThresholdReached = true;
        PublishAckedLines(State);
        log($"Connected via SignalR, resuming from line {State.LinesProcessed}");
        context.Beat();

        // A resumed session can be told a path its transcript has already left; the seed and replay read it next.
        FollowMovedTranscript();

        context.Housekeeping.OnConnected();

        // The server's frontier can exceed the local line count when the transcript was replaced while nothing
        // watched it. That is quarantined rather than seeded, and the loop below never runs.
        if (!await SeedCursorByteOffsetAsync(State, State.LinesProcessed, _cursorGuard, stop)) {
            log("cursor_transcript_rewrite_detected: initial resume frontier beyond local transcript — quarantined, exiting");
            _stop.Cancel();
        }

        var route = await _canonical.OpenAsync(State.LinesProcessed, stop);

        // Resumed mid-session: rebuild what the lines before the cursor would have fed, such as a tool
        // that opened before it, which idle-end would otherwise mistake for an idle agent, or a canonical route's
        // projection. At line 0 the drain delivers the whole file and feeds every consumer itself.
        if (State.LinesProcessed > 0) {
            var replay = new List<TranscriptReplayConsumer>();
            if (route is { } routeReplay) replay.Add(routeReplay.Consumer(stop));
            if (State.SecondaryRoots is { } secondaryRoots) replay.Add(SecondaryRootsReplay(secondaryRoots, vendor));
            if (CreatedPullRequestAdapters.For(vendor) is { } prAdapter) replay.Add(CreatedPullRequestsReplay(State, vendor, prAdapter, time, log));
            if (ToolCallTracking.TracksClaudeToolCalls(vendor, isSessionWatcher: agentId is null)) replay.Add(ToolCallTracking.ClaudePendingToolCallsReplay(State.PendingClaudeToolCalls));
            if (ToolCallTracking.TracksCodexToolCalls(vendor)) replay.Add(ToolCallTracking.CodexWatcherStateReplay(State, isChildWatcher: agentId is not null));
            if (ToolCallTracking.TracksCopilotToolCalls(vendor, TranscriptPath, State.CopilotHostMissing)) replay.Add(new(WindowOnly: false, line => { ToolCallTracking.UpdateCopilotPendingToolCalls(State.PendingCopilotToolCalls, line); return false; }));
            await TranscriptReplay.ReplayAsync(TranscriptPath, State.LinesProcessed, replay, stop, log, _progress.Tick);
            route?.Replayed();
        }
    }

    // A transport's task outlives a stop, so a stop has to end the wait here or nothing does. Being given up ends it too: a
    // single drain waits on the host's drain token, which that leaves alone, and a registration made after it has nothing
    // left to detach it.
    async Task<int> ConnectAsync(CancellationToken stop, TimeSpan? budget = null) {
        if (Abandoned?.Invoke() == true && HasLostClaim()) throw new OperationCanceledException($"{source.Key} was given up on before its connect");

        // The first connect and every re-registration: a connection may reach another server, and a source that went raw
        // gets another chance.
        _canonical.Reset();

        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(stop, _givenUp.Token);

        var connect = transport.ConnectAsync(source, abandon.Token);

        try {
            return await (budget is { } limit ? connect.WaitAsync(limit, time, abandon.Token) : connect.WaitAsync(abandon.Token));
        } catch (Exception ex) when (ex is TimeoutException or OperationCanceledException && !connect.IsCompleted) {
            ConnectAbandoned?.Invoke(connect);

            // It may still fault later; observing it keeps that from surfacing as an unobserved exception.
            _ = connect.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            await abandon.CancelAsync();

            throw;
        }
    }

    void CancelRun() => _stop.Cancel();

    // The marker is read only under claims: a watcher holds none, and kcap disable stops one by signal, final drain and all.
    // Under a daemon it is what an older kcap leaves, with no frame sent and the claim still in place.
    bool HasLostClaim() {
        if (LostClaim) return true;
        if (MayRecord()) return false;

        LostClaim = true;
        context.Log($"{source.Key} is no longer this recorder's; stopping with no final drain");
        _stop.Cancel();

        return true;
    }

    bool MayRecord() =>
        Abandoned?.Invoke() != true
     && (claims is null || (claims.Keeps(source.Key) && !DisabledSessions.IsDisabledByPerson(source.SessionId, context.Server.Config)));

    IRowStamper Stamper => _sharedStamper?.Sending ?? stamper;

    /// <summary>The source's history on this machine, when it keeps one. One for this recorder's life: it knows which
    /// opening of the source is its own.</summary>
    HistoryRecorder? History =>
        _sharedStamper is { } shared ? _history ??= new(source, context.History!, shared, time, context.Server, context.RedactionClock, context.Log, () => !LostClaim && MayRecord()) : null;

    void Subscribe() {
        if (_subscribed) return;

        _subscribed              =  true;
        transport.StopRequested += OnStopRequestedAsync;
        transport.Reconnected   += RegisterAgainAsync;
    }

    void Unsubscribe() {
        if (!_subscribed) return;

        _subscribed              =  false;
        transport.StopRequested -= OnStopRequestedAsync;
        transport.Reconnected   -= RegisterAgainAsync;
    }

    // A transport raises to a snapshot of its handlers, so one can run after this recorder is disposed. Neither
    // handler may throw, the log included: the raiser awaits them in turn, and a throw would starve the
    // recorders after it.
    Task OnStopRequestedAsync(string key, string reason) {
        if (key != source.Key) return Task.CompletedTask;

        TryLog($"Received StopWatcher signal: {reason}");

        // Off the raiser's thread, which every other source's stop waits behind.
        Interlocked.Exchange(ref _stopRequested, 1);
        _stop.CancelOffThread();

        return Task.CompletedTask;
    }

    async Task RegisterAgainAsync() {
        try {
            if (HasLostClaim()) return;

            var rewound = await GatedReregisterAsync(_rewindGate, State, ct => ConnectAsync(ct), _cursorGuard, _stop.Token);
            PublishAckedLines(State);

            if (!rewound) {
                // The rewind quarantined the session and moved neither frontier: exit as a detected rewrite does.
                TryLog("cursor_transcript_rewrite_detected: reconnect frontier beyond local transcript — quarantined, exiting");
                _stop.Cancel();
            }
        } catch (ObjectDisposedException) {
        } catch (Exception ex) {
            TryLog($"Re-register after reconnect failed: {ex.Message}");

            if (FailsOnLostRegistration) Volatile.Write(ref _registrationLost, ex);
        }
    }

    void TryLog(string message) {
        try {
            context.Log(message);
        } catch {
            // A failing log must not reach the transport's other subscribers.
        }
    }

    void FollowMovedTranscript() {
        if (source.Vendor != "claude") return;

        if (File.Exists(TranscriptPath)) {
            _transcriptSeen = true;

            return;
        }

        if ((!_transcriptSeen && State.LinesProcessed == 0) || ClaudeTranscriptMove.Find(TranscriptPath) is not { } moved) return;

        context.Log($"Transcript moved to {moved}; following it");
        TranscriptPath = moved;
    }

    // A rewrite trip has already discarded the unsent batch and quarantined the session.
    void OnCursorRewriteDetected() {
        context.Log("cursor_transcript_rewrite_detected: discarding unsent batch and exiting (session quarantined)");
        _stop.Cancel();
    }

    Task<IReadOnlyList<string>> DrainNewLinesGatedAsync(bool isFinalDrain, CancellationToken ct) {
        // A recorder woken from housekeeping its host gave up on would otherwise read, title and capture for nobody.
        if (Abandoned?.Invoke() == true && HasLostClaim()) return Task.FromResult<IReadOnlyList<string>>([]);

        if (State.LinesProcessed == 0) TranscriptPath = context.Housekeeping.ResolveTranscript(TranscriptPath);
        context.Housekeeping.RefreshTranscript(TranscriptPath);

        return GatedDrainNewLinesAsync(_rewindGate, State, ct, isFinalDrain, _cursorGuard, OnCursorRewriteDetected);
    }

    /// <summary>Splits a total wait into consecutive chunks of at most <paramref name="maxSlice"/>, so the caller can
    /// beat between them. A non-positive total yields no chunks.</summary>
    public static IReadOnlyList<TimeSpan> HeartbeatSlices(TimeSpan total, TimeSpan maxSlice) {
        var slices    = new List<TimeSpan>();
        var remaining = total;

        while (remaining > TimeSpan.Zero) {
            var chunk = remaining < maxSlice ? remaining : maxSlice;
            slices.Add(chunk);
            remaining -= chunk;
        }

        return slices;
    }

    /// <summary>Vendors whose recorder sends from the first line instead of holding lines back until a real turn:
    /// their start hook, or Antigravity's pre-spawn post, registers the session before anything is read.</summary>
    internal static bool SkipsThresholdBuffering(string vendor) => vendor is "antigravity" or "cursor" or "mistral-vibe" or "grok" or "muse";

    /// <summary>A checkout mutated before the restart, which a resumed recorder's drain never shows its roots.</summary>
    internal static TranscriptReplayConsumer SecondaryRootsReplay(SecondaryRepoRoots roots, string vendor) =>
        new(WindowOnly: false, line => {
            roots.OnLine(vendor, line);
            return roots.IsFull;
        });

    internal static void ObserveCreatedPullRequest(WatchState state, string vendor, ICreatedPullRequestAdapter adapter, string line, TimeProvider time, Action<string>? log = null) {
        adapter.Observe(line, state.CreatedPullRequestEvidence);

        foreach (var (pr, callId) in state.CreatedPullRequestEvidence.Drain()) {
            if (state.LinkedPullRequests.Contains((pr.Owner, pr.RepoName, pr.Number)) || state.PendingCreatedPullRequests.Contains(pr)) continue;
            if (pr.NamedInReply && state.PendingCreatedPullRequests.Exists(p => (p.Owner, p.RepoName, p.Number) == (pr.Owner, pr.RepoName, pr.Number))) continue;

            state.PendingCreatedPullRequests.Add(pr.NamedInReply ? pr with { UnconfirmedAt = time.GetUtcNow() } : pr);
            log?.Invoke($"Created PR found: {pr.Url} ({vendor}{(callId is null ? "" : $" call {callId}")}{(pr is { UnconfirmedAt: null, NamedInReply: false } ? "" : ", unconfirmed")})");
        }
    }

    /// <summary>A PR created before a restart: nothing records what was linked, and the server takes a PR it
    /// already has as a no-op. It also rebuilds the calls still waiting for a result.</summary>
    internal static TranscriptReplayConsumer CreatedPullRequestsReplay(WatchState state, string vendor, ICreatedPullRequestAdapter adapter, TimeProvider time, Action<string>? log = null) =>
        new(WindowOnly: false, line => {
            ObserveCreatedPullRequest(state, vendor, adapter, line, time, log);
            return false;
        });

    /// <summary>A harness-native title the server is known to record suppresses LLM titling for good. A transcript
    /// title only a server with harness titles records suppresses it only once the server is known to have them: an
    /// unanswered probe must not cost an older server its only title, and on a newer one the harness title outranks
    /// a generated title anyway. Generation starts at the first assistant reply, or after five events when none has
    /// carried text: a one-shot run ends with fewer than five, and its title has to be under way before it exits.</summary>
    internal static bool ShouldGenerateLlmTitle(WatchState state, string? agentId) =>
        state is { TitleGenerated: false, TitleInFlight: false, TitleAttempts: < 5, ThresholdReached: true, HarnessTitleSeen: false, FirstUserText: not null }
     && (state.FirstAssistantText is not null || state.EventCount >= 5)
     && agentId is null
     && state is not { InlineHarnessTitleSeen: true, ServerRecordsHarnessTitles: true };

    /// <summary>How long shutdown waits for a title still generating, from the time already spent since shutdown began.
    /// Nothing at all once the connection is gone, since the title could not be sent.</summary>
    internal static TimeSpan ShutdownTitleBudget(bool connected, bool stopRequested, TimeSpan sinceShutdown) =>
        connected ? (stopRequested ? ShutdownTitleDeadline : UnhurriedShutdownTitleDeadline) - sinceShutdown : TimeSpan.Zero;

    /// <summary>Waits up to <paramref name="budget"/> for <paramref name="pending"/>, calling <paramref name="beat"/>
    /// before each heartbeat slice of the wait. False when it is still running at the end, for the caller to abandon.</summary>
    internal static async Task<bool> AwaitPendingTitleAsync(Task? pending, TimeSpan budget, TimeProvider time, Action beat, CancellationToken ct = default) {
        if (pending is null || pending.IsCompleted) return true;

        foreach (var slice in HeartbeatSlices(budget, HeartbeatSlice)) {
            beat();

            try {
                await pending.WaitAsync(slice, time, ct);
            } catch (TimeoutException) when (!pending.IsCompleted) {
                continue;
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                return pending.IsCompleted;
            } catch {
                // the generation's own failure: it is over, which is all shutdown waits for
            }

            return true;
        }

        return pending.IsCompleted;
    }

    internal static void ObserveTitleLine(WatchState state, string vendor, string sessionId, string line) {
        switch (TranscriptTitleLines.Classify(vendor, sessionId, line)) {
            case TranscriptTitleLineKind.RecordedByEveryServer:     state.HarnessTitleSeen       = true; break;
            case TranscriptTitleLineKind.RecordedWithHarnessTitles: state.InlineHarnessTitleSeen = true; break;
        }
    }

    internal static bool RepoPayloadChanged(RepositoryPayload? current, RepositoryPayload? lastSent) {
        if (current is null) {
            return false;
        }

        if (lastSent is null) {
            return true;
        }

        return current.Owner  != lastSent.Owner
         || current.RepoName  != lastSent.RepoName
         || current.Branch    != lastSent.Branch
         || current.PrNumber  != lastSent.PrNumber
         || current.PrUrl     != lastSent.PrUrl
         || current.PrTitle   != lastSent.PrTitle
         || current.PrHeadRef != lastSent.PrHeadRef;
    }

    // Shared by every EvidenceScanner call site: the scanner already resolved and validated completeness.
    public static void ApplyEvidenceRepo(WatchState state, RepositoryPayload repo) {
        state.Repository             = repo;
        state.RepositoryFromEvidence = true;
    }

    // No-op when state.EvidenceScanner is null (every non-Claude or already-in-repo session) or already done. A line can
    // probe a repository root, which takes seconds.
    internal static async Task ApplyEvidenceScanAsync(WatchState state, string vendor, IReadOnlyList<string> newLines, bool isFinalDrain, Action? progress = null) {
        if (state.EvidenceScanner is not { Done: false } scanner) return;

        foreach (var line in newLines) {
            progress?.Invoke();

            if (await scanner.OnLineAsync(vendor, line) is { } repo) {
                ApplyEvidenceRepo(state, repo);

                return;
            }
        }

        if (isFinalDrain && await scanner.PromoteReadFallbackAsync() is { } fallback) {
            ApplyEvidenceRepo(state, fallback);
        }
    }

    static string TruncateForTitle(string text, int maxLength) {
        var firstLine  = text.AsSpan();
        var newlineIdx = firstLine.IndexOfAny('\r', '\n');

        if (newlineIdx >= 0) {
            firstLine = firstLine[..newlineIdx];
        }

        if (firstLine.Length <= maxLength) {
            return firstLine.ToString().Trim();
        }

        var truncated = firstLine[..maxLength];
        var lastSpace = truncated.LastIndexOf(' ');

        if (lastSpace > maxLength / 2) {
            truncated = truncated[..lastSpace];
        }

        return $"{truncated.ToString().Trim()}...";
    }

    async Task GenerateTitleAsync(WatchState state) {
        var log = context.Log;

        try {
            var result = await context.Housekeeping.GenerateTitleAsync(state.FirstUserText!, state.FirstAssistantText, state.TitleCancellation);

            if (result is null) {
                log($"Title generation attempt {state.TitleAttempts}/5 returned no usable result (CLI failure, refusal-like output, or empty title)");
                state.TitleInFlight = false;

                return;
            }

            log($"Title usage: model={result.Model} input={result.InputTokens} output={result.OutputTokens} cost=${result.CostUsd:F4}");

            await PostTitleAsync(state, result);
        } catch (Exception ex) {
            log($"Title generation failed: {ex.Message}");
            state.TitleInFlight = false;
        }
    }

    async Task SendInitialTitleAsync(string sessionId, string title) {
        try {
            if (HasLostClaim()) return;

            await transport.SendTitleAsync(sessionId, title, CancellationToken.None);
            context.Log($"Initial title sent: {title}");
        } catch (Exception ex) {
            context.Log($"Initial title send failed: {ex.Message}");
        }
    }

    async Task PostTitleAsync(WatchState state, ClaudeCliResult title) {
        try {
            // A generation can finish long after its recorder was given up on.
            if (!HasLostClaim()) {
                await transport.UpdateTitleAsync(
                    source.SessionId, title.Result, title.Model, title.InputTokens, title.OutputTokens, title.CacheReadTokens, title.CacheWriteTokens, CancellationToken.None);
                context.Log($"LLM title generated: {title.Result}");
                state.TitleGenerated = true;
            }
        } catch (Exception ex) {
            context.Log($"LLM title send failed: {ex.Message}");
        }

        state.TitleInFlight = false;
    }

    IEnumerable<string> Progressing(IEnumerable<string> lines) {
        foreach (var line in lines) {
            _progress.Tick();

            yield return line;
        }
    }

    /// <summary>Asks about every line delivered, whichever way it goes, because the stamper keeps its place by position.
    /// Null when no line has a stamp</summary>
    Dictionary<int, LineStamp>? StampLines(IReadOnlyList<string> rawLines, IReadOnlyList<int> lineNumbers) {
        Dictionary<int, LineStamp>? stamps = null;

        for (var i = 0; i < rawLines.Count; i++) {
            if (Stamper.StampFor(lineNumbers[i], rawLines[i]) is { } stamp) (stamps ??= [])[lineNumbers[i]] = stamp;
        }

        return stamps;
    }

    /// <summary>
    /// One poll: reads the lines past the cursor, feeds what tracks them, and sends them. The cursor moves only
    /// past lines the send confirmed, so a failed send re-reads them next poll: event ids are deterministic, so
    /// resending is idempotent. Returns the lines this poll read.
    /// </summary>
    internal async Task<IReadOnlyList<string>> DrainNewLines(
            WatchState          state,
            CancellationToken   ct,
            bool                isFinalDrain            = false,
            CursorRewriteGuard? cursorGuard             = null,
            Action?             onCursorRewriteDetected = null
        ) {
        try {
            return await DrainAndSendAsync(state, ct, isFinalDrain, cursorGuard, onCursorRewriteDetected);
        } finally {
            SaveSentHashes(state);
        }
    }

    async Task<IReadOnlyList<string>> DrainAndSendAsync(
            WatchState          state,
            CancellationToken   ct,
            bool                isFinalDrain,
            CursorRewriteGuard? cursorGuard,
            Action?             onCursorRewriteDetected
        ) {
        var sessionId      = source.SessionId;
        var agentId        = source.AgentId;
        var vendor         = source.Vendor;
        var transcriptPath = TranscriptPath;
        var log            = context.Log;

        try {
            if (!File.Exists(transcriptPath)) {
                return [];
            }

            // A quarantined Cursor session delivers nothing more, and a pending hook barrier holds this poll,
            // so a line cannot be normalized ahead of the attachment it depends on.
            if (vendor == "cursor") {
                if (_markers.IsQuarantined(sessionId)) {
                    return [];
                }

                if (_markers.BarrierPending(sessionId, time.GetUtcNow(), CursorMarkers.DefaultBarrierBound)) {
                    return [];
                }
            }

            var cursorGuardOldOffset    = state.CursorByteOffset;
            var priorLineCursorForGuard = state.LinesProcessed;

            // Decided before the read: only the periodic full-prefix re-hash needs the whole file, so any other
            // poll reads a window starting near the guard's prior zone and an idle poll allocates almost nothing.
            var cursorFullPrefixPollNow  = false;
            var cursorBoundedReadFrom    = 0L;
            var cursorGuardPollCountPeek = 0;

            if (vendor == "cursor" && cursorGuard is not null) {
                // The first poll seeds the baseline too: without it a rewrite before poll N has nothing to be
                // caught against, and poll N would bless the rewritten file as the original. The count is only
                // peeked here and committed after the read, or a failed read would skip a due re-hash.
                cursorGuardPollCountPeek = state.CursorGuardPollCount + 1;
                cursorFullPrefixPollNow = cursorGuardPollCountPeek == 1
                    || cursorGuardPollCountPeek % CursorFullPrefixVerifyEveryNPolls == 0;

                if (!cursorFullPrefixPollNow) {
                    cursorBoundedReadFrom = Math.Max(0, cursorGuardOldOffset - cursorGuard.TrailingBytes);
                }
            }

            // Only newline-terminated lines are read. A final line still being written is held back: sending
            // its truncated prefix and advancing past it would drop the completed line for good. Large tool
            // results are slow to flush and get caught mid-write. The next drain re-reads it once complete.
            async Task<NewTranscriptLines> ReadFrom(int line) {
                await using var stream = OpenTranscript?.Invoke(transcriptPath) ?? new FileStream(
                    transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

                // Cursor captures the raw bytes this read decodes from, so the guard hashes exactly what
                // produced the lines rather than a later read of a file that may have changed.
                return await TranscriptReader.ReadNewCompleteLinesAsync(
                    stream, line,
                    isFinalDrain ? IncompleteFinalLinePolicy.ConsumeIfComplete : IncompleteFinalLinePolicy.Hold,
                    ct, captureRawBytes: vendor == "cursor",
                    rawBytesReadFrom: cursorBoundedReadFrom,
                    newRangeByteOffset: vendor == "cursor" ? cursorGuardOldOffset : null,
                    lineOffsets: state.LineOffsets);
            }

            var lineMap = state.LineMap ??= NewLineMap();
            var read    = lineMap is null
                ? await ReadFrom(state.LinesProcessed)
                : await ReadRewritableAsync(state.LinesProcessed, lineMap, state.LineOffsets, ReadFrom,
                    isFinalDrain || lineMap.PollIsDue(RewrittenPrefixCheckEveryNPolls), ct);

            // The next poll reads again, and at shutdown the tail spool after the final drain does.
            if (read is not { } drainRead) {
                log("Transcript kept changing under every read; reading it again next poll");

                return [];
            }

            if (vendor == "cursor" && cursorGuard is not null) {
                state.CursorGuardPollCount = cursorGuardPollCountPeek;
            }

            // Only meaningful for the final drain, which flags the session needs-import rather than drop a
            // truncated tail. Live drains hold routinely.
            if (isFinalDrain) {
                state.FinalDrainHeldIncompleteLine = drainRead.HeldIncompleteFinalLine;
            }

            // The length this read was capped at, not a fresh sample: bytes appended since would be hashed and
            // checkpointed as part of a batch that never saw them, and skipped for good on the next poll.
            var cursorGuardNewLength   = drainRead.SnapshotByteLength;
            var cursorGuardSnapshot    = drainRead.SnapshotBytes;
            var cursorGuardSnapshotAt  = drainRead.SnapshotStartOffset;
            byte[]? cursorGuardVerifiedRange = null;

            if (vendor == "cursor" && cursorGuard is not null && cursorGuardSnapshot is not null) {
                // A shrink trips the guard even though nothing new was read.
                if (!cursorGuard.VerifyNotShrunk(cursorGuardNewLength, cursorGuardOldOffset)) {
                    onCursorRewriteDetected?.Invoke();
                    return [];
                }

                // Independent of growth: an in-place rewrite of checkpointed bytes need not change the length.
                if (!cursorGuard.VerifyPriorZone(cursorGuard.HashPriorZone(cursorGuardSnapshot, cursorGuardSnapshotAt))) {
                    onCursorRewriteDetected?.Invoke();
                    return [];
                }

                if (cursorGuardNewLength > cursorGuardOldOffset) {
                    var rangeLength = (int)(cursorGuardNewLength - cursorGuardOldOffset);
                    var rangeBytes  = cursorGuardSnapshot.AsSpan((int)(cursorGuardOldOffset - cursorGuardSnapshotAt), rangeLength);
                    cursorGuard.RecordNewRangeRead(cursorGuardOldOffset, rangeLength, rangeBytes);
                }

                if (cursorFullPrefixPollNow) {
                    var sample = new CursorAppendOnlyProbe.Sample(
                        cursorGuardSnapshot.Length, CursorAppendOnlyProbe.Sha256Hex(cursorGuardSnapshot));

                    if (!cursorGuard.VerifyFullPrefix(sample, cursorGuardSnapshot)) {
                        onCursorRewriteDetected?.Invoke();
                        return [];
                    }
                }
            }

            // Cut the read itself at a held line: the raw-line consumers below must see what follows
            // it once, on the poll that delivers it.
            var captured = HeldLine.Capture(drainRead.Lines, drainRead.LineNumbers,
                (reason, count) => log($"Capture loss: {count} record(s), {CaptureLossMarker.ReasonName(reason)}"), _progress.Tick);
            if (captured.Consumed < drainRead.Lines.Count) {
                drainRead = drainRead with {
                    Lines        = drainRead.Lines.GetRange(0, captured.Consumed),
                    LineNumbers  = drainRead.LineNumbers.GetRange(0, captured.Consumed),
                    NextPosition = drainRead.LineNumbers[captured.Consumed]
                };
            }

            var newLineNumbers = drainRead.LineNumbers;
            var newLines       = captured.Lines;
            // The server drops a line numbered at or below one it took, so a shorter file never
            // lowers the cursor; only a reconnect rewind does. Lines written below it after a shrink
            // are never sent, and the log line below is all that says so: kcap import resumes from
            // the server's cursor too.
            var linesRead = Math.Max(drainRead.NextPosition, state.LinesProcessed);

            if (drainRead.NextPosition < state.LinesProcessed) {
                if (!state.ShrinkLogged) {
                    state.ShrinkLogged = true;
                    log($"Transcript is shorter than the line cursor ({drainRead.NextPosition} < {state.LinesProcessed}); keeping the cursor, lines below it are not sent");
                }
            } else {
                state.ShrinkLogged = false;
            }

            state.Commits = state.Commits.Collect();

            // Before the USAGE lines go on, which aren't transcript steps. The created_at anchors USAGE recency,
            // and the pending count suppresses idle-end while a long command runs.
            if (vendor == "antigravity") {
                foreach (var l in Progressing(newLines)) {
                    AntigravityLiveUsage.UpdateAntigravityPendingToolCalls(state, l);
                    if (AntigravityLiveUsage.TryGetAntigravityCreatedAt(l) is { } ca) state.LastAntigravityCreatedAt = ca;
                }
            }

            // Neither is added below the threshold: a line injected there would duplicate on the re-read, or be
            // lost on a failed flush. Both watermarks are committed after a successful send, so a failed batch
            // re-reads the rows.
            var antigravityGenMax = -1L;
            if (vendor == "antigravity" && (agentId is not null || state.ThresholdReached)) {
                antigravityGenMax = AntigravityLiveUsage.AppendAntigravityUsageLines(
                    state, newLines, newLineNumbers, transcriptPath, state.LastAntigravityCreatedAt, context.Housekeeping.ReadAntigravityUsage, log);
            }

            if (vendor == "kiro" && (agentId is not null || state.ThresholdReached)) {
                KiroLiveUsage.AppendKiroUsageBackfillLines(state, newLines, newLineNumbers, transcriptPath, log);
            }

            // The chat log lags the transcript, so this runs on drains that read no new transcript line too.
            if (vendor == "copilot" && agentId is null && state.ThresholdReached && CopilotPaths.IsVsCodeLocalTranscript(transcriptPath)) {
                CopilotLocalUsage.Append(state, newLines, newLineNumbers, transcriptPath, sessionId, _copilotLocalWarnings.Write);
            }

            // A session watcher below the threshold re-reads its buffered lines every poll; only lines past them are
            // activity, or a session that never takes a turn could never go idle.
            if (newLines.Count > 0 && (agentId is not null || state.ThresholdReached || linesRead > state.LinesReadAhead)) {
                state.LastActivityAt          = time.GetUtcNow();
                // New activity restarts the idle measure, so discard disconnected time accrued
                // before it (draining only happens while connected, so DisconnectedSince is null).
                state.AccumulatedDisconnected = TimeSpan.Zero;
            }

            // Raw lines: an oversized function_call_output redacts to a placeholder with no call_id, which would
            // strand the call and pin toolInFlight true for good. Never gated on title phase or threshold.
            if (ToolCallTracking.TracksCodexToolCalls(vendor)) {
                foreach (var line in Progressing(drainRead.Lines)) {
                    ToolCallTracking.UpdateCodexPendingToolCalls(state.PendingCodexToolCalls, line);
                }
            }

            if (ToolCallTracking.TracksCopilotToolCalls(vendor, transcriptPath, state.CopilotHostMissing)) {
                foreach (var line in Progressing(drainRead.Lines)) {
                    ToolCallTracking.UpdateCopilotPendingToolCalls(state.PendingCopilotToolCalls, line);
                }
            }

            if (CopilotShutdown.TracksCopilotShutdown(vendor, agentId, transcriptPath)) {
                state.CopilotShutdownSeenAt = CopilotShutdown.CopilotShutdownAfter(state.CopilotShutdownSeenAt, drainRead.Lines, time.GetUtcNow(), state.StartedAt);
            }

            state.ObserveCodexReadings?.Invoke(drainRead.Lines);

            // Capture-loss markers have no tool IDs; local completion tracking needs raw lines.
            if (ToolCallTracking.TracksClaudeToolCalls(vendor, isSessionWatcher: agentId is null)) {
                foreach (var line in Progressing(drainRead.Lines)) {
                    ToolCallTracking.UpdateClaudePendingToolCalls(state.PendingClaudeToolCalls, line);
                }
            }

            // Secondary checkouts, from raw lines and ahead of the threshold buffering below: a
            // mutation in a session's first lines must register before the buffer flushes, and an
            // oversized Write redacts to a placeholder with no path. Only paths are read.
            if (state.SecondaryRoots is { } secondaryRoots) {
                var knownRoots = secondaryRoots.Roots.Count;
                foreach (var line in Progressing(drainRead.Lines)) secondaryRoots.OnLine(vendor, line);
                if (secondaryRoots.Roots.Count > knownRoots) log($"Probing secondary checkouts for a PR: {string.Join(", ", secondaryRoots.Roots)}");
            }

            if (CreatedPullRequestAdapters.For(vendor) is { } prAdapter) {
                foreach (var line in Progressing(drainRead.Lines)) ObserveCreatedPullRequest(state, vendor, prAdapter, line, time, log);
            }

            // A Codex collab child folds its own turn state, so it can post its stop once done and idle. Raw lines
            // again, in the other direction: a redacted response_item reads as no activity, so a re-engaged child
            // would be reported stopped while working.
            if (vendor == "codex" && agentId is not null) {
                foreach (var line in Progressing(drainRead.Lines)) {
                    state.CodexSubagentTurn.Observe(line);
                }
            }

            // Capture first user text (needed for title generation)
            if (state is { TitleGenerated: false, FirstUserText: null } && agentId is null) {
                // If we resumed from a later position, scan from the beginning of the file
                if (state is { LinesProcessed: > 0, FullFileScanDone: false }) {
                    log("Scanning full file for first user text (resumed from later position)");

                    try {
                        await using var scanStream = new FileStream(transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var       scanReader = new StreamReader(scanStream);

                        while (await scanReader.ReadLineAsync(ct) is { } scanLine) {
                            _progress.Tick();

                            if (string.IsNullOrWhiteSpace(scanLine)) {
                                continue;
                            }

                            var userText = TranscriptLineText.TryExtractUserText(scanLine, vendor, _parseErrors);

                            if (userText is null) {
                                continue;
                            }

                            TranscriptLineText.SetFirstUserText(state, userText, log);

                            if (state.FirstUserText is not null) {
                                break;
                            }
                        }

                        state.FullFileScanDone = true;
                    } catch (Exception ex) {
                        log($"Full file scan for user text failed: {ex.Message}");
                    }
                }

                if (state.FirstUserText is null && newLines.Count > 0) {
                    foreach (var userText in Progressing(newLines).Select(line => TranscriptLineText.TryExtractUserText(line, vendor, _parseErrors)).OfType<string>()) {
                        TranscriptLineText.SetFirstUserText(state, userText, log);

                        if (state.FirstUserText is not null) {
                            break;
                        }
                    }
                }

                if (state.FirstUserText is not null) {
                    log($"First user text captured ({state.FirstUserText.Length} chars)");
                }

                // Send truncated user text as the initial title immediately
                // (deferred until threshold is reached for session watchers)
                if (state is { InitialTitleSent: false, FirstUserText: not null, ThresholdReached: true } && agentId is null) {
                    state.InitialTitleSent = true;
                    _                      = SendInitialTitleAsync(sessionId, TruncateForTitle(state.FirstUserText, 80));
                }
            }

            // Count events and capture assistant context for LLM title generation
            if (state is { TitleGenerated: false } && agentId is null && newLines.Count > 0) {
                foreach (var line in Progressing(newLines)) {
                    if (TranscriptLineText.IsEvent(line, vendor)) {
                        state.EventCount++;
                    }

                    if (state.FirstAssistantText is null) {
                        var assistantText = TranscriptLineText.TryExtractAssistantText(line, vendor);

                        if (assistantText is not null) {
                            state.FirstAssistantText = assistantText.Length > 300 ? assistantText[..300] : assistantText;
                            log($"First assistant text captured ({state.FirstAssistantText.Length} chars)");
                        }
                    }

                    if (!state.HarnessTitleSeen) ObserveTitleLine(state, vendor, sessionId, line);
                }
            }

            if (ShouldGenerateLlmTitle(state, agentId)) {
                log($"Triggering LLM title generation (attempt {state.TitleAttempts + 1}/5, events: {state.EventCount})");
                state.TitleInFlight = true;
                state.TitleAttempts++;
                state.PendingTitle  = GenerateTitleAsync(state);
            }

            switch (agentId) {
                // A session nobody took a turn in sends no lines (e.g. one that only ran
                // <local-command-caveat> commands). The cursor stays put while buffering, so every
                // poll re-reads all the unsent lines: the buffer is replaced, never appended to, or
                // it would fill with copies. Subagent watchers never buffer.
                case null when !state.ThresholdReached && newLines.Count > 0: {
                    var previouslyBuffered = state.BufferedLines.Count;
                    state.BufferedLines.Clear();
                    state.BufferedLines.AddRange(newLines);
                    state.BufferedLineNumbers.Clear();
                    state.BufferedLineNumbers.AddRange(newLineNumbers);
                    state.LinesReadAhead = linesRead;

                    if (!TranscriptLineText.ShouldFlushBuffer(state.BufferedLines, vendor, _parseErrors)) {
                        if (state.BufferedLines.Count != previouslyBuffered) {
                            log($"Buffering {state.BufferedLines.Count}/{WatchState.TranscriptThreshold} line(s) until a real turn");
                        }

                        return newLines;
                    }

                    log($"Flushing {state.BufferedLines.Count} buffered line(s)");
                    state.ThresholdReached = true;
                    state.BufferedLines.Clear();
                    state.BufferedLineNumbers.Clear();

                    // Send the initial title now that we're flushing
                    if (state is { InitialTitleSent: false, FirstUserText: not null }) {
                        state.InitialTitleSent = true;
                        _                      = SendInitialTitleAsync(sessionId, TruncateForTitle(state.FirstUserText, 80));
                    }

                    break;
                }
                case null when !state.ThresholdReached:
                    // No new content lines while buffering — track file position
                    state.LinesReadAhead = linesRead;

                    return newLines;
            }

            // After the threshold decision, so the drain that flushes the buffered lines carries it.
            if (vendor == "copilot" && agentId is null && !CopilotPaths.IsVsCodeLocalTranscript(transcriptPath)) {
                CopilotMoveMarker.Append(
                    state, newLines, newLineNumbers, transcriptPath, sessionId, context.Housekeeping.VsCodeWorkspaceStorageDirs, time.GetUtcNow(), log);
            }

            // Kiro's live context-% has to be on the first send: the server dedupes Kiro events by canonical id.
            if (vendor == "kiro" && newLines.Count > 0) {
                newLines = KiroLiveUsage.EnrichKiroContextUsage(newLines, transcriptPath, _kiroWarnings);
            }

            await ApplyEvidenceScanAsync(state, vendor, newLines, isFinalDrain, _progress.Tick);

            // Only include repository info when it has changed since last send
            var repoToSend = RepoPayloadChanged(state.Repository, state.LastSentRepository)
                ? state.Repository
                : null;

            // Blank lines advance the line cursor with no send to ack them, so the byte frontier has to advance in
            // the same step. Left behind, the next bounded read would re-read those bytes while numbering lines
            // from the advanced cursor, and the next real line would go out under a wrong number with its ack
            // mapped to the wrong offset.
            void AdvanceCursorBlankByteFrontierInLockstep() {
                if (vendor != "cursor" || cursorGuard is null || cursorGuardSnapshot is null
                 || linesRead <= priorLineCursorForGuard || cursorGuardNewLength <= cursorGuardOldOffset) {
                    return;
                }

                var blankLineCount     = linesRead - priorLineCursorForGuard;
                var rangeLength        = (int)(cursorGuardNewLength - cursorGuardOldOffset);
                var rangeBytes         = cursorGuardSnapshot.AsSpan((int)(cursorGuardOldOffset - cursorGuardSnapshotAt), rangeLength);
                var advancedByteOffset = TranscriptReader.ByteOffsetForAckedLines(rangeBytes, cursorGuardOldOffset, blankLineCount);

                state.CursorByteOffset = advancedByteOffset;

                var trailingLength = (int)Math.Min(cursorGuard.TrailingBytes, advancedByteOffset);
                var trailingHash   = trailingLength <= 0
                    ? CursorAppendOnlyProbe.Sha256Hex(ReadOnlySpan<byte>.Empty)
                    : CursorAppendOnlyProbe.Sha256Hex(
                          cursorGuardSnapshot.AsSpan((int)(advancedByteOffset - trailingLength - cursorGuardSnapshotAt), trailingLength));

                cursorGuard.Checkpoint(advancedByteOffset, trailingHash);
            }

            // A commit filed with no line after it, such as a subagent's under its parent, still goes now.
            if (newLines.Count == 0 && repoToSend is null && state.Commits.Pending is not { Length: > 0 }) {
                AdvanceCursorBlankByteFrontierInLockstep();

                // Nothing to send — safe to advance past blank/whitespace lines
                state.LinesProcessed = linesRead;

                return newLines;
            }

            try {
                // Re-read the same byte range just before sending: a rewrite racing between the read above and
                // this send discards the unsent batch and never advances state.
                if (vendor == "cursor" && cursorGuard is not null && cursorGuardNewLength > cursorGuardOldOffset) {
                    var rangeLength = (int)(cursorGuardNewLength - cursorGuardOldOffset);
                    var rangeBuffer = new byte[rangeLength];

                    await using (var verifyStream = new FileStream(
                            transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
                        verifyStream.Position = cursorGuardOldOffset;
                        var rangeRead = await TranscriptReader.ReadFullyAsync(verifyStream, rangeBuffer, ct);

                        if (!cursorGuard.VerifyNewRange(rangeBuffer.AsSpan(0, rangeRead), cursorGuardOldOffset, rangeLength)) {
                            onCursorRewriteDetected?.Invoke();

                            return newLines;
                        }
                    }

                    // The freshest verified copy of the bytes about to go, so the checkpoint below can map the
                    // server's acked line count to a precise offset within them.
                    cursorGuardVerifiedRange = rangeBuffer;
                }

                var stamps = StampLines(drainRead.Lines, drainRead.LineNumbers);

                // After a connect or a failed send, a canonical route projects the lines before the cursor first.
                if (newLines.Count > 0 && await _canonical.OpenAsync(state.LinesProcessed, ct) is { } route) {
                    using var budget = new CancellationTokenSource(isFinalDrain ? FinalDrainReplayBudget : Timeout.InfiniteTimeSpan, time);
                    using var replay = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);

                    await TranscriptReplay.ReplayAsync(transcriptPath, state.LinesProcessed, [route.Consumer(replay.Token)], replay.Token, log, _progress.Tick);
                    route.Replayed();
                }

                // SignalR dispatch binds by arity; the record payload keeps additive fields compatible.
                var batch = new TranscriptBatch {
                    SessionId       = sessionId,
                    AgentId         = agentId,
                    Lines           = newLines.ToArray(),
                    LineNumbers     = newLineNumbers.ToArray(),
                    Repository      = repoToSend,
                    Vendor          = vendor,
                    ObservedCommits = state.Commits.Pending,
                };

                ChunkedSend? sent;

                try {
                    sent = await TranscriptBatchBuffer.SendAsync(
                        batch,
                        async chunk => {
                            if (Volatile.Read(ref _rewindOwed)) throw new IOException("The server's position from the last registration is not applied yet, so the batch was not sent.");

                            if (await _canonical.TrySendAsync(chunk, stamps, state.LinesProcessed, ct)) return null;

                            var ack = await transport.SendBatchAsync(chunk, ct);

                            return vendor == "cursor" ? ack : null;
                        },
                        () => {
                            // Each send has a budget of its own, so a batch of slow chunks could outlast a claim's grace.
                            context.Beat();

                            // A recorder can stall anywhere in a tick, and what it read before that may no longer be its to send.
                            if (HasLostClaim()) return false;

                            // A barrier can appear between chunks, after the initial admission check.
                            return vendor != "cursor"
                                || !(_markers.IsQuarantined(sessionId) || _markers.BarrierPending(sessionId, time.GetUtcNow(), CursorMarkers.DefaultBarrierBound));
                        });
                } finally {
                    // A send can use its whole budget, failed or not, and what follows the drain has budgets of its own.
                    context.Beat();
                }

                if (sent is not { } outcome) return newLines;

                var cursorAckNextLine = outcome.AckedNextLine;

                if (newLines.Count > 0) {
                    log(cursorAckNextLine is { } nextLine
                        ? $"Sent {newLines.Count} line(s) via SignalR (acked next-line {nextLine})"
                        : $"Sent {newLines.Count} line(s) via SignalR");
                }

                if (repoToSend is not null) {
                    log("Sent updated repository info via SignalR");
                }

                // Cursor's cursor is the server's acked frontier, not the raw line count sent: a blocked line
                // re-delivers next poll, and an ignored one still advances past.
                state.LinesProcessed = cursorAckNextLine ?? linesRead;
                if (outcome.Complete) state.Commits = state.Commits.Delivered(batch.ObservedCommits);
                if (drainRead.Lines.Count > 0) Stamper.Acknowledged(state.LinesProcessed - 1);

                if (cursorAckNextLine is not null) {
                    // Only the bytes the ack covers: a partly disposed batch acks fewer lines than were sent, and
                    // an unacked tail checkpointed as delivered would never be sent again. With nothing grown this
                    // poll there is no verified range, and the snapshot length equals the old offset anyway.
                    var ackedLineCount  = cursorAckNextLine.Value - priorLineCursorForGuard;
                    var ackedByteOffset = cursorGuardVerifiedRange is not null
                        ? TranscriptReader.ByteOffsetForAckedLines(cursorGuardVerifiedRange, cursorGuardOldOffset, ackedLineCount)
                        : cursorGuardNewLength;

                    state.CursorByteOffset = ackedByteOffset;

                    if (cursorGuard is not null) {
                        // From this poll's snapshot, never a fresh read: a rewrite landing while the ack was in
                        // flight would be blessed as the new baseline instead of caught.
                        var trailingLength = (int)Math.Min(cursorGuard.TrailingBytes, ackedByteOffset);
                        var trailingHash   = trailingLength <= 0 || cursorGuardSnapshot is null
                            ? CursorAppendOnlyProbe.Sha256Hex(ReadOnlySpan<byte>.Empty)
                            : CursorAppendOnlyProbe.Sha256Hex(
                                  cursorGuardSnapshot.AsSpan((int)(ackedByteOffset - trailingLength - cursorGuardSnapshotAt), trailingLength));

                        cursorGuard.Checkpoint(ackedByteOffset, trailingHash);
                    }
                }

                if (antigravityGenMax > state.LastAntigravityGenIdx)
                    state.LastAntigravityGenIdx = antigravityGenMax;

                foreach (var anchor in state.KiroUsagePendingAnchors)
                    state.KiroUsageEmittedAnchors.Add(anchor);

                state.CopilotLocalUsage?.Commit();

                if (state.CopilotMoveMarkerStaged) (state.CopilotMoveMarkerSent, state.CopilotMoveMarkerStaged) = (true, false);

                if (repoToSend is not null) {
                    state.LastSentRepository = repoToSend;
                }
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                if (newLines.Count > 0) {
                    log($"SendTranscriptBatch failed, will retry from line {state.LinesProcessed}: {ex.Message}");
                } else {
                    // A repo-only batch puts no transcript lines at risk, so advance and leave the retry to the next
                    // repo detection. Any lines this poll read were blank, so the byte frontier moves with the cursor.
                    AdvanceCursorBlankByteFrontierInLockstep();

                    state.LinesProcessed    = linesRead;
                    state.LastRepoDetection = time.GetUtcNow();
                    log($"Repo info send failed, will retry in 60s: {ex.Message}");
                }
            }

            return newLines;
        } catch (Exception ex) when (ex is IOException || (isFinalDrain && ex is UnauthorizedAccessException)) {
            log($"Error reading file: {ex.Message}");
        } catch (OperationCanceledException) {
        }

        return [];
    }

    // Restoring a checkpoint drops the turns after it from Copilot's events.jsonl, and the next prompt is
    // appended to the shorter file.
    static bool RewritesTranscriptInPlace(string vendor) => vendor == "copilot";

    // Kept for `kcap import` and for the next watcher of this transcript, which number lines through it.
    TranscriptRenumbering Numbering => new(context.Server.Config, context.Server.Url);

    void RecordNumbering(TranscriptLineMap map) {
        if (source.AgentId is null) Numbering.Record(source.SessionId, map);
    }

    TranscriptLineMap? NewLineMap() {
        if (!RewritesTranscriptInPlace(source.Vendor)) return null;
        if (source.AgentId is not null) return new();

        var recorded = Numbering.Read(source.SessionId);

        return recorded is null
            ? new TranscriptLineMap([(0, 0)], [], Numbering.ReadHashes(source.SessionId))
            : new TranscriptLineMap(recorded.Segments, recorded.Kept, Numbering.ReadHashes(source.SessionId));
    }

    // The hashes of the lines below the cursor, which the server holds, are what the next watcher compares against.
    void SaveSentHashes(WatchState state) {
        if (source.AgentId is not null || state.LineMap is not { } map) return;

        var sent = Math.Min(map.ToFile(state.LinesProcessed), map.Known);
        if (sent == map.HashesSaved) return;

        if (Numbering.SaveHashes(source.SessionId, map.Hashes, map.HashesSaved, sent)) map.HashesSaved = sent;
    }

    /// <summary>
    /// Reads past <paramref name="sentCursor"/> in a transcript its agent can rewrite, with each line numbered as it
    /// is sent. The line before the cursor is read again to check it is unchanged, and with
    /// <paramref name="wholePrefix"/> every line below it is. When one changed, or the file is now shorter than the
    /// cursor, the lines from the first one the rewrite changed are numbered on from the cursor and read again.
    /// A line sent before the rewrite was found is not sent again. Lines a watcher before this one read are taken as
    /// they now are, since nothing recorded them. Null when the file changed under every read.
    /// </summary>
    async Task<NewTranscriptLines?> ReadRewritableAsync(
            int                                 sentCursor,
            TranscriptLineMap                   map,
            TranscriptLineIndex?                offsets,
            Func<int, Task<NewTranscriptLines>> readFrom,
            bool                                wholePrefix,
            CancellationToken                   ct
        ) {
        // Each rewrite found moves the cursor back, so this ends unless the file keeps changing under the reads.
        for (var attempt = 0; attempt < 3; attempt++) {
            var cursor    = map.ToFile(sentCursor);
            var verifying = cursor > 0 && map.Known >= cursor;
            var read      = await readFrom(verifying ? cursor - 1 : Math.Min(map.Known, cursor));

            int? rewrittenAt = null;

            if (verifying) {
                var check   = read.LineNumbers is [var first, ..] && first == cursor - 1 ? read.Lines[0] : null;
                var suspect = read.NextPosition < cursor || !map.Matches(cursor - 1, check);

                if (suspect || wholePrefix) {
                    var at = await map.FirstChangedLineAsync(TranscriptPath, cursor, ct);
                    if (at < cursor) {
                        rewrittenAt = at;
                    } else if (suspect) {
                        // Unchanged read from the top, as a final line consumed without its newline is: only the
                        // offsets the first read seeked by are suspect.
                        offsets?.Reset();
                        read = await readFrom(cursor);
                    }
                }
            } else {
                // Lines below the cursor whose hashes were never saved are taken as the file has them; the ones that
                // were are compared first, or a rewrite of them would be taken in as what was sent. A change at or past
                // the cursor is only content the server has not got, which the read below takes in.
                var compared = Math.Min(map.Known, cursor);
                var at       = compared > 0 ? await map.FirstChangedLineAsync(TranscriptPath, compared, ct) : 0;
                if (at < compared) {
                    rewrittenAt = at;
                } else {
                    map.Observe(read.Lines, read.LineNumbers, Math.Min(read.NextPosition, cursor));
                    if (read.NextPosition < cursor) rewrittenAt = read.NextPosition;
                }
            }

            if (rewrittenAt is { } changed) {
                context.Log($"Transcript was rewritten from line {changed}; numbering the lines after it from {sentCursor}");
                map.Rewritten(changed, sentCursor, cursor);
                RecordNumbering(map);
                offsets?.Reset();
                wholePrefix = false;
                continue;
            }

            map.Observe(read.Lines, read.LineNumbers, read.NextPosition);

            var lines   = new List<string>(read.Lines.Count);
            var numbers = new List<int>(read.Lines.Count);
            if (map.Match(read.Lines, read.LineNumbers, cursor)) RecordNumbering(map);
            for (var i = 0; i < read.Lines.Count; i++) {
                if (read.LineNumbers[i] < cursor || map.HeldBack(read.LineNumbers[i], sentCursor)) continue;
                lines.Add(read.Lines[i]);
                numbers.Add(map.ToSent(read.LineNumbers[i]));
            }

            return read with { Lines = lines, LineNumbers = numbers, NextPosition = map.ToSent(read.NextPosition) };
        }

        return null;
    }

    /// <summary>Spool only records beyond the acknowledged source frontier.</summary>
    internal async Task<TranscriptSpool.AppendResult?> SpoolUndeliveredTranscriptTailAsync(
            TranscriptSpool      transcriptSpool,
            int                  linesProcessed,
            CommitObservation    commits,
            CancellationToken    ct,
            TimeSpan?            redactionLimit = null,
            TranscriptLineIndex? lineOffsets    = null,
            TranscriptLineMap?   lineMap        = null
        ) {
        var sessionId      = source.SessionId;
        var agentId        = source.AgentId;
        var vendor         = source.Vendor;
        var transcriptPath = TranscriptPath;
        var log            = context.Log;

        if (!File.Exists(transcriptPath)) return null;

        // A quarantined source must not escape through spool replay.
        if (vendor == "cursor" && _markers.IsQuarantined(sessionId)) {
            log($"Cursor session {sessionId} is quarantined; skipping shutdown-tail spool "
              + "(no line-number path may keep feeding a corrupted cursor)");

            return null;
        }

        NewTranscriptLines? read;
        try {
            async Task<NewTranscriptLines> ReadFrom(int line) {
                await using var stream = OpenTranscript?.Invoke(transcriptPath) ?? new FileStream(
                    transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

                return await TranscriptReader.ReadNewCompleteLinesAsync(
                    stream, line, IncompleteFinalLinePolicy.ConsumeIfComplete, ct, lineOffsets: lineOffsets);
            }

            // The final drain may have been cut off before its read, so this can be the first to see a rewrite.
            read = lineMap is null
                ? await ReadFrom(linesProcessed)
                : await ReadRewritableAsync(linesProcessed, lineMap, lineOffsets, ReadFrom, wholePrefix: true, ct);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // Nothing is left that could say what the final drain missed, and a mark is the only way those lines survive.
            log($"Shutdown-tail spool: failed to read transcript for {sessionId}: {ex.Message}");
            MarkForImport(transcriptSpool, $"shutdown tail: transcript could not be read: {ex.Message}");

            return TranscriptSpool.AppendResult.MarkedNeedsImport;
        }

        if (read is not { } tail) {
            log($"Shutdown-tail spool: transcript for {sessionId} kept changing under every read");
            MarkForImport(transcriptSpool, "shutdown tail: transcript kept being rewritten while it was read");

            return TranscriptSpool.AppendResult.MarkedNeedsImport;
        }

        commits = commits.Collect();

        if (tail.Lines.Count == 0 && commits.Pending is not { Length: > 0 }) return null;

        var limit    = redactionLimit is { } l && l > MinShutdownTailRedaction ? l : MinShutdownTailRedaction;
        var redacted = TranscriptCapture.EncodeTail(tail.Lines, tail.LineNumbers, new RedactionBudget(context.RedactionClock, limit),
            HeldLine.Redacted,
            (reason, count) => log($"Shutdown capture loss: {count} record(s), {CaptureLossMarker.ReasonName(reason)}"));
        var unredacted = redacted.Consumed < tail.Lines.Count ? tail.LineNumbers[redacted.Consumed] : (int?)null;

        // Redaction can run for seconds, and a spooled tail goes out on the next drain pass.
        if (HasLostClaim()) return null;

        var batch = new TranscriptBatch {
            SessionId = sessionId, AgentId = agentId, Vendor = vendor,
            Lines = [..redacted.Lines], LineNumbers = [..tail.LineNumbers.Take(redacted.Consumed)], ObservedCommits = commits.Pending
        };
        // The spool keeps raw lines, which carry no stamp, and projects them only when it drains
        _ = StampLines(tail.Lines.GetRange(0, redacted.Consumed), tail.LineNumbers);
        var result = TranscriptSpool.AppendResult.Appended;
        if (batch.Lines.Length > 0 || commits.Pending is { Length: > 0 }) {
            // A chunk with more to follow leaves its later commits to the next, and an import carries no commits, so it
            // spools only with room left for them on their own.
            var commitsOnly = commits.Pending is { Length: > 0 } pending ? TranscriptSpool.BuildTranscriptSpoolBatch(sessionId, agentId, vendor, [], [], pending) : null;
            var spooled     = false;
            foreach (var chunk in TranscriptBatchBuffer.Split(batch)) {
                // An append can stall on the disk, and the rest is no longer this recorder's to spool once that wakes.
                if (spooled && HasLostClaim()) return null;

                result = transcriptSpool.Append(sessionId,
                    TranscriptSpool.BuildTranscriptSpoolBatch(sessionId, agentId, vendor, chunk.Lines, chunk.LineNumbers!, chunk.ObservedCommits, chunk.MoreFollows,
                        CanonicalVendors.Contains(vendor) ? transcriptPath : null),
                    chunk.MoreFollows ? commitsOnly : null);
                if (result != TranscriptSpool.AppendResult.Appended) {
                    if (spooled && commitsOnly is not null && !HasLostClaim() && transcriptSpool.Append(sessionId, commitsOnly) != TranscriptSpool.AppendResult.Appended)
                        log($"Commits of {sessionId} could not be spooled at shutdown; they are sent again when its watcher resumes");
                    break;
                }
                spooled = true;
            }
        }

        if (result == TranscriptSpool.AppendResult.Appended && unredacted is { } line) {
            log($"Line {line} of {sessionId} still cannot be redacted in time; spooled the {batch.Lines.Length} line(s) before it");
            MarkForImport(transcriptSpool, $"shutdown tail: redaction of line {line} timed out");
            HeldLine.ReleaseBelow(line + 1);
            if (redacted.Consumed > 0) Stamper.Acknowledged(line - 1);

            return TranscriptSpool.AppendResult.MarkedNeedsImport;
        }

        switch (result) {
            case TranscriptSpool.AppendResult.Appended:
                HeldLine.ReleaseBelow(tail.NextPosition);
                if (tail.Lines.Count > 0) Stamper.Acknowledged(tail.NextPosition - 1);
                log($"Spooled {tail.Lines.Count} undelivered transcript line(s) at shutdown for "
                  + $"{sessionId} — will replay on the next global drain");

                break;
            case TranscriptSpool.AppendResult.MarkedNeedsImport:
                log($"Undelivered transcript tail for {sessionId} could not be spooled (cap exhausted "
                  + "or write failed); session flagged needs-import — recover via `kcap import`");

                break;
        }

        return result;
    }

    void MarkForImport(TranscriptSpool spool, string reason) {
        if (HasLostClaim()) return;

        if (!spool.MarkNeedsImport(source.SessionId, reason)) context.Log($"Could not mark {source.Key} for import: the marker was not written");
    }

    /// <summary>
    /// Moves the cursor back to a server frontier found behind it on reconnect. False, with neither frontier
    /// moved, when <paramref name="serverPosition"/> can't be resolved to an exact byte offset: the session has
    /// been quarantined, and the caller exits as it does for a detected rewrite.
    /// </summary>
    internal Task<bool> ApplyReconnectRewindAsync(WatchState state, int serverPosition, CursorRewriteGuard? cursorGuard, CancellationToken ct) =>
        SeedCursorByteOffsetAsync(state, serverPosition, cursorGuard, ct);

    /// <summary>
    /// Sets the cursor to a server-given line, and for Cursor its true byte offset too, as one step. Both a
    /// reconnect rewind and the initial registration go through here, so a resumed recorder's line and byte
    /// frontiers agree from its first poll. The guard's checkpoint resets, so its zone checks start clean there.
    /// </summary>
    /// <remarks>
    /// <paramref name="lineNumber"/> is the server's acknowledged frontier, which can exceed the local line
    /// count when the transcript was truncated or replaced while nothing watched it. A clamped offset would
    /// seed the guard against the wrong file, so that returns false and quarantines the session, leaving the
    /// offset and checkpoint alone; the caller must not advance the line cursor either.
    /// </remarks>
    internal async Task<bool> SeedCursorByteOffsetAsync(WatchState state, int lineNumber, CursorRewriteGuard? cursorGuard, CancellationToken ct) {
        if (source.Vendor != "cursor" || cursorGuard is null) {
            state.LinesProcessed = lineNumber;
            return true;
        }

        var resolved = await TranscriptReader.ResolveByteOffsetForLineAsync(TranscriptPath, lineNumber, ct);

        if (resolved is null) {
            _markers.Quarantine(
                source.SessionId,
                $"cursor_transcript_rewrite_detected: session {source.SessionId} zone=resume_frontier — "
              + $"server-acknowledged line {lineNumber} exceeds the local transcript's line count");

            return false;
        }

        state.CursorByteOffset = resolved.Value.ByteOffset;
        state.LinesProcessed   = resolved.Value.LineNumber;
        cursorGuard.ResetCheckpoint();

        return true;
    }

    /// <summary>Registers through <paramref name="register"/> and, when the server's frontier is behind the cursor,
    /// rewinds to it with <see cref="ApplyReconnectRewindAsync"/>, all under <paramref name="gate"/>, the gate
    /// <see cref="GatedDrainNewLinesAsync"/> holds. Does nothing for a source registered on the connection with that
    /// registration's server position applied. False, with neither frontier moved, when the rewind quarantined the
    /// session. The waits beat: the run loop makes them too, and the server can take long to answer a registration.</summary>
    internal async Task<bool> GatedReregisterAsync(
            SemaphoreSlim gate, WatchState state, Func<CancellationToken, Task<int>> register, CursorRewriteGuard? cursorGuard, CancellationToken ct) {
        while (!await gate.WaitAsync(HeartbeatSlice, ct)) context.Beat();

        try {
            // The run loop and a reconnect's handler can both come for one connection.
            if (!RegistrationOwed) return true;

            Volatile.Write(ref _rewindOwed, true);

            var serverPosition = await BeatingAsync(register(ct));

            if (serverPosition < state.LinesProcessed) {
                TryLog($"Server behind ({serverPosition} vs {state.LinesProcessed}), rewinding to resend gap");
                Volatile.Write(ref _owedRewindTo, serverPosition);

                if (!await ApplyReconnectRewindAsync(state, serverPosition, cursorGuard, ct)) return false;

                // Usage lines and the move marker sit above the server's frontier, so it cannot say whether it lost them
                // with the gap.
                state.CopilotLocalUsage?.ForgetSent();
                (state.CopilotMoveMarkerSent, state.CopilotMoveLookups, state.CopilotMoveNextLookupAt) = (false, 0, default);
            }

            Volatile.Write(ref _owedRewindTo, -1);
            Volatile.Write(ref _rewindOwed, false);

            return true;
        } finally {
            gate.Release();
        }
    }

    bool RegistrationOwed => !transport.IsRegistered(source) || Volatile.Read(ref _rewindOwed);

    // Ends when work does, which honours its own token.
    async Task<T> BeatingAsync<T>(Task<T> work) {
        while (true) {
            await ((Task)work).WaitAsync(HeartbeatSlice, time).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (work.IsCompleted) return await work;

            context.Beat();
        }
    }

    /// <summary>Runs <see cref="DrainNewLines"/> under <paramref name="gate"/>, the counterpart of
    /// <see cref="GatedReregisterAsync"/>. The wait beats: it can last as long as the server takes to answer.</summary>
    internal async Task<IReadOnlyList<string>> GatedDrainNewLinesAsync(
            SemaphoreSlim       gate,
            WatchState          state,
            CancellationToken   ct,
            bool                isFinalDrain            = false,
            CursorRewriteGuard? cursorGuard             = null,
            Action?             onCursorRewriteDetected = null
        ) {
        while (!await gate.WaitAsync(HeartbeatSlice, ct)) context.Beat();

        try {
            var drained = await DrainNewLines(state, ct, isFinalDrain, cursorGuard, onCursorRewriteDetected);
            PublishAckedLines(state);
            return drained;
        } finally {
            gate.Release();
        }
    }
}
