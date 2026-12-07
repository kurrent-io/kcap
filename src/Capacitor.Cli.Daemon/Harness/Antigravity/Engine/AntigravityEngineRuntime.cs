using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Capacitor.Cli.Core;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

/// <summary>
/// <see cref="IHostedAgentRuntime"/> for an Antigravity agent running on the desktop app's bundled engine: one
/// long-lived engine process holding one cascade, driven over its local API. Turns run one at a time, and a turn
/// is over when the cascade reports IDLE after having reported RUNNING, or after the engine acknowledged a cancel
/// of that turn.
/// <para>The engine also runs the model on its own, when a command it put in the background finishes. A RUNNING with
/// no turn open is such a run: it is a turn like any other, and queued input waits for it.</para>
/// <para>Every permission prompt is answered exactly once: the engine never times one out, so a prompt left
/// unanswered holds the turn forever.</para>
/// <para>A resumed runtime never emits a step of the conversation it reopened (<see cref="EngineStepTranslator.MarkHistory"/>),
/// and is <see cref="Reopened"/>: the server already holds the session, and no turn reaches the engine before
/// <see cref="ReleaseFirstTurn"/>.</para>
/// </summary>
internal sealed class AntigravityEngineRuntime : IHostedAgentRuntime, IAcpTranscriptSource {
    sealed record PendingTurn(string Text, TaskCompletionSource? Written, Guid? DispatchId);

    sealed class TurnState {
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool SelfStarted;
        // The earlier turn whose cancel was still out when this self-started run opened; that cancel names the
        // cascade, so it ends this run too.
        public TurnState? UnderCancelOf;
        public bool SawRunning;
        public bool Accepted;
        public bool InterruptWanted;
        public bool Interrupted;
        public bool CancelLanded;
        public TaskCompletionSource? CancelDone;
    }

    const string RunningStatus        = "CASCADE_RUN_STATUS_RUNNING";
    const string IdleStatus           = "CASCADE_RUN_STATUS_IDLE";
    const string DenyInstruction      = "Not permitted for this agent.";
    const int    TranscriptCapacity   = 2000;
    const int    PendingTurnsCapacity = 64;

    static readonly TimeSpan CancelBound = TimeSpan.FromSeconds(2);
    static readonly TimeSpan JoinBound   = TimeSpan.FromSeconds(5);
    static readonly TimeSpan AnswerBound = TimeSpan.FromSeconds(10);

    /// <summary>The engine answers <c>SendUserCascadeMessage</c> when it accepts the message (well under a second,
    /// even for a turn that then runs for minutes), so this bounds only a wedged engine.</summary>
    internal static readonly TimeSpan SendBound = TimeSpan.FromSeconds(30);

    // The engine stamps a step with its own clock; the margin keeps a message it took from reading as older than its send.
    static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(1);

    // A resubscribe waits first, doubling up to the cap, so an engine that closes every stream right after its
    // snapshot is not resubscribed in a loop; a stream that stayed open past StableStream starts the delay over.
    static readonly TimeSpan FirstResubscribeDelay = TimeSpan.FromSeconds(1);
    static readonly TimeSpan MaxResubscribeDelay   = TimeSpan.FromSeconds(30);
    static readonly TimeSpan StableStream          = TimeSpan.FromSeconds(60);

    // Delays before each retry of a failed permission answer.
    static readonly TimeSpan[] AnswerBackoff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    readonly ILanguageServerProcess _proc;
    readonly ILanguageServerClient  _client;
    readonly string                 _cascadeId;
    readonly string                 _modelId;
    readonly string?                _model;
    readonly string                 _cwd;
    readonly EnginePermissionPolicy _policy;
    readonly ILogger                _logger;
    readonly TimeProvider           _time;
    readonly Action?                _onDisposed;
    readonly EngineStepTranslator   _translator;
    readonly JsonElement            _subscribeBody;

    readonly Channel<AcpEventEnvelope> _transcript;
    readonly Channel<PendingTurn>      _pendingTurns;
    readonly TranscriptWriter          _writer;
    readonly Lock                      _stateLock   = new();
    // Held across deciding a turn edge and stamping it on the clock, so two edges cannot reach the clock in the
    // opposite order to the one they were decided in. Taken before _stateLock, never after.
    readonly Lock                      _clockLock   = new();
    readonly SemaphoreSlim             _turnGate    = new(1, 1);
    readonly CancellationTokenSource   _ownerCts    = new();
    readonly TaskCompletionSource      _terminalTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly HashSet<uint>             _answered    = [];

    readonly Task _streamTask;
    readonly Task _turnWorkerTask;

    readonly TaskCompletionSource? _firstTurnRelease;

    TurnState?            _turn;
    TurnState?            _cancelling;
    bool                  _terminal;
    int?                  _exitCode;
    int                   _reconnects = 1;
    TaskCompletionSource? _termination;
    int                   _disposed;

    public AntigravityEngineRuntime(
            ILanguageServerProcess proc,
            ILanguageServerClient  client,
            string                 cascadeId,
            string                 modelId,
            string?                model,
            string                 cwd,
            EnginePermissionPolicy policy,
            ILogger                logger,
            TimeProvider           time,
            Action?                onDisposed,
            TranscriptJournal?     journal,
            JsonElement?           history = null
        ) {
        _proc          = proc;
        _client        = client;
        _cascadeId     = cascadeId;
        _modelId       = modelId;
        _model         = model;
        _cwd           = cwd;
        _policy        = policy;
        _logger        = logger;
        _time          = time;
        _onDisposed    = onDisposed;
        _translator    = new EngineStepTranslator(model, cwd, logger);
        _subscribeBody = SubscribeBody(cascadeId);
        if (history is { } reopened) {
            _translator.MarkHistory(reopened);
            _firstTurnRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        _transcript = Channel.CreateBounded<AcpEventEnvelope>(
            new BoundedChannelOptions(TranscriptCapacity)
                { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropOldest });
        _writer = new TranscriptWriter(_transcript.Writer, journal, logger, "Antigravity engine");

        // Wait mode paired with TryWrite makes a full queue a refusal instead of a silent drop.
        _pendingTurns = Channel.CreateBounded<PendingTurn>(
            new BoundedChannelOptions(PendingTurnsCapacity)
                { SingleReader = false, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });

        // A reopened session's note is the event whose acceptance proves the server records it again.
        EmitEnvelope(_firstTurnRelease is null
            ? new AcpEventEnvelope(Kind: AcpEventKind.SessionStarted, Cwd: cwd, Model: model, RawSessionId: cascadeId)
            : new AcpEventEnvelope(Kind: AcpEventKind.SystemNote, Text: "Session reopened after a kcap daemon restart.", TimestampIso: NowIso()));

        _streamTask     = Task.Run(RunStreamAsync);
        _turnWorkerTask = Task.Run(RunTurnWorkerAsync);
    }

    /// <summary>Assigned by the factory before the first turn; a null clock stamps nothing.</summary>
    internal AgentActivityClock? ActivityClock { get; set; }

    /// <summary>Recorded in the resume ledger only: the server knows no such transport, so registration still says "pty".</summary>
    internal const string Transport = "antigravity-app-engine";

    public string Vendor              => "antigravity";
    public string ResumeTransport     => Transport;
    public int    Pid                 => _proc.Pid;
    public bool   EmitsTerminalOutput => false;

    public bool HasExited => IsTerminal || _proc.HasExited;

    /// <summary>The code this runtime settled on when it went terminal itself; otherwise the engine's own.</summary>
    public int? ExitCode {
        get {
            lock (_stateLock) {
                if (_terminal) return _exitCode;
            }

            return _proc.HasExited ? _proc.ExitCode : null;
        }
    }

    public bool Reopened => _firstTurnRelease is not null;

    public void ReleaseFirstTurn() => _firstTurnRelease?.TrySetResult();

    public bool LostWorkAtResume => _firstTurnRelease is not null && _translator.HistoryHadWorkInFlight;

    public string  AcpSessionId  => _cascadeId;
    public string  Cwd           => _cwd;
    public string? ResolvedModel => _model;
    public ChannelReader<AcpEventEnvelope> Envelopes => _transcript.Reader;

    bool IsTerminal {
        get {
            lock (_stateLock) return _terminal;
        }
    }

    public async IAsyncEnumerable<byte[]> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default) {
        await _terminalTcs.Task.WaitAsync(ct).ConfigureAwait(false);
        yield break;
    }

    public Task SendUserInputAsync(string text) => EnqueueTurn(text, acknowledgeWrite: false);

    public Task SendUserInputAndWaitForWriteAsync(string text) => EnqueueTurn(text, acknowledgeWrite: true);

    public Task<Task> SendDispatchedInputAsync(string text, Guid dispatchId) =>
        InputAdmission.Of(EnqueueTurn(text, acknowledgeWrite: true, dispatchId));

    /// <summary>Queues behind the turn in flight without holding the gate itself, so a termination is never
    /// blocked by a waiter.</summary>
    public async Task WaitForTurnIdleAsync(CancellationToken ct) {
        await _turnGate.WaitAsync(ct).ConfigureAwait(false);
        _turnGate.Release();

        while (SelfStartedTurn() is { } running) await running.Done.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    TurnState? SelfStartedTurn() {
        lock (_stateLock) return _turn is { SelfStarted: true } turn ? turn : null;
    }

    Task EnqueueTurn(string text, bool acknowledgeWrite, Guid? dispatchId = null) {
        var written = acknowledgeWrite ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;

        if (_pendingTurns.Writer.TryWrite(new PendingTurn(text, written, dispatchId)))
            return written?.Task ?? Task.CompletedTask;

        InputNotAdmittedException refused;

        if (IsTerminal) {
            refused = new InputNotAdmittedException("Antigravity engine runtime is terminal; this input was dropped.");
        } else {
            _logger.LogWarning("Antigravity engine: pending-turns queue full (capacity={Capacity}); rejecting this input.", PendingTurnsCapacity);
            EmitDaemonNotice(new AcpEventEnvelope(
                Kind: AcpEventKind.SystemNote,
                Text: $"Your message was not delivered — this agent's input queue is full ({PendingTurnsCapacity} waiting) "
                    + "while it works through an earlier message. Send it again once it catches up."));
            refused = new InputNotAdmittedException("Antigravity engine runtime's pending-turns queue is full; this input was dropped.");
        }

        if (written is null) throw refused;

        written.TrySetException(refused);

        return written.Task;
    }

    async Task RunTurnWorkerAsync() {
        var ct = _ownerCts.Token;

        try {
            if (_firstTurnRelease is { } release) await release.Task.WaitAsync(ct).ConfigureAwait(false);

            while (await _pendingTurns.Reader.WaitToReadAsync(ct).ConfigureAwait(false)) {
                while (_pendingTurns.Reader.TryRead(out var turn)) {
                    try {
                        await _turnGate.WaitAsync(ct).ConfigureAwait(false);
                    } catch (OperationCanceledException) {
                        // Terminal drains only what is still queued; a turn already taken is settled here.
                        turn.Written?.TrySetException(new InputNotAdmittedException("Antigravity engine runtime is terminal; this input was dropped."));
                        throw;
                    }

                    try {
                        await RunTurnAsync(turn, ct).ConfigureAwait(false);
                    } finally {
                        _turnGate.Release();
                    }
                }
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // Termination.
        } catch (Exception ex) {
            // Exiting without going terminal would leave a live-looking agent that never runs another turn.
            _logger.LogError(ex, "Antigravity engine: the turn worker failed (cascade={CascadeId}).", _cascadeId);
            EnterTerminal(1);
        }
    }

    async Task RunTurnAsync(PendingTurn pending, CancellationToken ct) {
        var turn = new TurnState();

        try {
            // The gate keeps user turns apart, so a turn already open here is one the engine started itself.
            while (true) {
                TurnState? ahead;
                Task?      cancelOut;

                lock (_clockLock) {
                    lock (_stateLock) {
                        if (_terminal) {
                            pending.Written?.TrySetException(new InputNotAdmittedException("Antigravity engine runtime is terminal; this input was dropped."));
                            return;
                        }

                        // A cancel names the cascade, so one still out when its run already ended would cancel this turn.
                        ahead     = _turn;
                        cancelOut = ahead is null ? _cancelling?.CancelDone?.Task : null;
                        if (ahead is null && cancelOut is null) _turn = turn;
                    }

                    if (ahead is null && cancelOut is null) ActivityClock?.SetTurnInFlight(true);
                }

                if (cancelOut is not null) {
                    await cancelOut.WaitAsync(ct).ConfigureAwait(false);
                    continue;
                }

                if (ahead is null) break;

                await ahead.Done.Task.WaitAsync(ct).ConfigureAwait(false);

                Task? aheadCancelling;
                lock (_stateLock) aheadCancelling = ahead.CancelDone?.Task;

                if (aheadCancelling is not null) await aheadCancelling.WaitAsync(ct).ConfigureAwait(false);
            }

            _writer.Write(AcpEventTranslator.BuildUserMessage(seq: 0, NowIso(), pending.Text) with { DispatchId = pending.DispatchId }, activity: null);

            Exception? failed = null;
            var        sentAt = _time.GetUtcNow() - ClockSkew;

            try {
                using var bound  = new CancellationTokenSource(SendBound, _time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);
                await _client.SendAsync(_cascadeId, pending.Text, _modelId, linked.Token).ConfigureAwait(false);
            } catch (Exception ex) when (!ct.IsCancellationRequested) {
                failed = ex;
            }

            // A refusal is definite, but a lost answer or a timeout may follow the engine taking the message: the turn
            // then stays open, so queued input and Escape still apply to that run.
            if (failed is not null) {
                var took = failed is LanguageServerRpcException ? false : await TookAfterLostSendAsync(pending.Text, sentAt, ct).ConfigureAwait(false);

                if (took is null) {
                    _logger.LogError(failed, "Antigravity engine: the engine stopped answering (cascade={CascadeId}); failing the agent.", _cascadeId);
                    EmitDaemonNotice(new AcpEventEnvelope(
                        Kind: AcpEventKind.SystemNote,
                        Text: "The agent stopped: its engine stopped answering, so it is not known whether your message reached it."));
                    pending.Written?.TrySetException(failed);
                    EnterTerminal(1);

                    return;
                }

                if (took == false) {
                    _logger.LogWarning(failed, "Antigravity engine: the engine refused a message (cascade={CascadeId}).", _cascadeId);
                    EmitDaemonNotice(new AcpEventEnvelope(
                        Kind: AcpEventKind.SystemNote,
                        Text: failed is OperationCanceledException
                            ? $"Your message did not reach the agent: the engine did not accept it within {SendBound.TotalSeconds:F0} seconds."
                            : $"Your message did not reach the agent: {failed.Message}"));
                    pending.Written?.TrySetException(failed);

                    return;
                }

                _logger.LogWarning(failed, "Antigravity engine: the engine took a message whose send failed (cascade={CascadeId}).", _cascadeId);
            }

            TaskCompletionSource? cancel;

            lock (_stateLock) {
                turn.Accepted = true;
                cancel        = turn.InterruptWanted ? BeginCancelLocked(turn) : null;
            }

            pending.Written?.TrySetResult();

            if (cancel is not null) _ = CancelTurnAsync(turn, cancel);

            await turn.Done.Task.WaitAsync(ct).ConfigureAwait(false);

            // The cancel names the cascade, not the turn: the next turn starts only once this turn's has returned.
            Task? cancelling;
            lock (_stateLock) cancelling = turn.CancelDone?.Task;

            if (cancelling is not null) await cancelling.WaitAsync(ct).ConfigureAwait(false);
        } finally {
            pending.Written?.TrySetException(new InvalidOperationException("Antigravity engine runtime stopped before this input was delivered."));

            TaskCompletionSource? adoptedCancel = null;

            lock (_clockLock) {
                bool settled;

                lock (_stateLock) {
                    // A run the stream reported while a message that never landed held the turn is the engine's own:
                    // it stays the turn until its IDLE, and an Escape held for the message applies to it.
                    if (ReferenceEquals(_turn, turn) && turn.SawRunning && !turn.Accepted && !_terminal) {
                        turn.SelfStarted = true;
                        turn.Accepted    = true;
                        adoptedCancel    = turn.InterruptWanted ? BeginCancelLocked(turn) : null;
                    } else if (ReferenceEquals(_turn, turn)) {
                        _turn = null;
                    }

                    settled = _turn is null;
                }

                if (settled) ActivityClock?.SetTurnInFlight(false);
            }

            if (adoptedCancel is not null) _ = CancelTurnAsync(turn, adoptedCancel);
        }
    }

    /// <summary>Whether the engine took a message whose send's answer was lost; null when the engine does not answer
    /// that either.</summary>
    async Task<bool?> TookAfterLostSendAsync(string text, DateTimeOffset since, CancellationToken ct) {
        try {
            using var bound  = new CancellationTokenSource(AnswerBound, _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);

            return await _client.TookMessageAsync(_cascadeId, text, since, linked.Token).WaitAsync(AnswerBound, _time, ct).ConfigureAwait(false);
        } catch (Exception ex) when (!ct.IsCancellationRequested) {
            _logger.LogWarning(ex, "Antigravity engine: could not read the cascade after a lost send (cascade={CascadeId}).", _cascadeId);

            return null;
        }
    }

    /// <summary>
    /// One subscription at a time. The stream can end without an end frame, so an end is treated like an error:
    /// while the engine is alive the runtime resubscribes after a backoff, once per stream that delivered a frame,
    /// and goes terminal when a stream drops before delivering any — a runtime with no subscription would never see
    /// its turn finish.
    /// A frame that fails to handle is skipped, never taken for a drop.
    /// </summary>
    async Task RunStreamAsync() {
        var ct    = _ownerCts.Token;
        var delay = FirstResubscribeDelay;

        while (!ct.IsCancellationRequested) {
            Exception? dropped = null;
            var        opened  = _time.GetTimestamp();

            try {
                await foreach (var frame in _client.StreamAsync("StreamAgentStateUpdates", _subscribeBody, ct).ConfigureAwait(false)) {
                    if (IsTerminal) return;

                    Volatile.Write(ref _reconnects, 1);

                    try {
                        await HandleFrameAsync(frame, ct).ConfigureAwait(false);
                    } catch (Exception ex) when (!ct.IsCancellationRequested) {
                        _logger.LogWarning(ex, "Antigravity engine: skipped an update it could not handle (cascade={CascadeId}).", _cascadeId);
                    }
                }
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                return;
            } catch (Exception ex) {
                dropped = ex;
            }

            if (ct.IsCancellationRequested || IsTerminal) return;

            if (_proc.HasExited) {
                _logger.LogWarning(dropped, "Antigravity engine: the engine exited (code={ExitCode}, cascade={CascadeId}). Log tail: {LogTail}",
                    _proc.ExitCode, _cascadeId, _proc.LogTail(4096));
                EnterTerminal(_proc.ExitCode ?? 1);

                return;
            }

            if (Interlocked.Exchange(ref _reconnects, 0) == 0) {
                _logger.LogError(dropped, "Antigravity engine: the update stream dropped again (cascade={CascadeId}); treating the agent as exited.", _cascadeId);
                EnterTerminal(1);

                return;
            }

            if (_time.GetElapsedTime(opened) >= StableStream) delay = FirstResubscribeDelay;

            _logger.LogWarning(dropped, "Antigravity engine: the update stream dropped (cascade={CascadeId}); resubscribing in {Delay}.", _cascadeId, delay);

            try {
                await Task.Delay(delay, _time, ct).ConfigureAwait(false);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                return;
            }

            if (IsTerminal) return;

            delay = delay * 2 < MaxResubscribeDelay ? delay * 2 : MaxResubscribeDelay;
        }
    }

    async Task HandleFrameAsync(JsonElement frame, CancellationToken ct) {
        if (!frame.TryGetProperty("update", out var update)) return;

        bool interrupting;
        lock (_stateLock) interrupting = _turn is { Interrupted: true };

        foreach (var envelope in _translator.Apply(update, interrupting)) EmitEnvelope(envelope);

        if (update.TryGetProperty("status", out _)) NoteRunStatus(_translator.RunStatus);

        foreach (var permission in _translator.PendingPermissions) {
            if (!_answered.Add(permission.StepIndex)) continue;

            if (await AnswerAsync(permission, ct).ConfigureAwait(false)) continue;

            EnterTerminal(1);

            return;
        }
    }

    /// <summary>
    /// Retries on a timer, not on the next frame: an engine holding a prompt sends no more frames. Each call is
    /// bounded, so a wedged one cannot stall the stream, and an answer that never lands fails the agent rather
    /// than leaving its turn held.
    /// </summary>
    async Task<bool> AnswerAsync(PendingPermission permission, CancellationToken ct) {
        var allow = _policy.Allows(permission);

        for (var attempt = 0; ; attempt++) {
            try {
                using var bound  = new CancellationTokenSource(AnswerBound, _time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);
                await _client.AnswerPermissionAsync(_cascadeId, permission.StepIndex, allow, allow ? null : DenyInstruction, linked.Token)
                    .WaitAsync(AnswerBound, _time, ct)
                    .ConfigureAwait(false);

                return true;
            } catch (Exception ex) when (!ct.IsCancellationRequested) {
                // The engine may refuse an answer for a step its cancel already ended; the turn ends with the cancel.
                // A cancel still out may yet fail, so until it lands the answer is retried.
                if (TurnCancelLanded()) {
                    _logger.LogDebug(ex, "Antigravity engine: the permission prompt on step {Step} was not answered; its turn was interrupted (cascade={CascadeId}).",
                        permission.StepIndex, _cascadeId);

                    return true;
                }

                if (attempt == AnswerBackoff.Length) {
                    _logger.LogError(ex, "Antigravity engine: could not answer the permission prompt on step {Step} (cascade={CascadeId}); failing the agent.",
                        permission.StepIndex, _cascadeId);

                    return false;
                }

                _logger.LogWarning(ex, "Antigravity engine: answering the permission prompt on step {Step} failed (cascade={CascadeId}); retrying.",
                    permission.StepIndex, _cascadeId);
            }

            await Task.Delay(AnswerBackoff[attempt], _time, ct).ConfigureAwait(false);
        }
    }

    bool TurnCancelLanded() {
        lock (_stateLock) return _turn is { CancelLanded: true };
    }

    /// <summary>A turn whose cancel the engine acknowledged ends on the next IDLE even if no RUNNING was seen: that
    /// IDLE is the cancel landing, not the subscription's stale snapshot.</summary>
    void NoteRunStatus(string? status) {
        TurnState? finished = null;

        lock (_clockLock) {
            var opened = false;

            lock (_stateLock) {
                if (_terminal) return;

                if (_turn is not { } turn) {
                    if (status != RunningStatus) return;

                    _turn  = new TurnState { SelfStarted = true, SawRunning = true, Accepted = true };
                    opened = true;

                    if (_cancelling is { } earlier) {
                        _turn.UnderCancelOf = earlier;
                        _turn.Interrupted   = true;
                    }
                } else if (status == RunningStatus) {
                    turn.SawRunning = true;
                } else if (status == IdleStatus && (turn.SawRunning || turn.CancelLanded)) {
                    finished = turn;
                    _turn    = null;
                }
            }

            // A user turn's end is stamped by its worker, once the turn's outstanding cancel has returned.
            if (opened) ActivityClock?.SetTurnInFlight(true);
            else if (finished is { SelfStarted: true }) ActivityClock?.SetTurnInFlight(false);
        }

        if (finished is null) return;

        if (finished.Interrupted)
            foreach (var envelope in _translator.SettleOpenCalls()) EmitEnvelope(envelope);

        finished.Done.TrySetResult();
    }

    string NowIso() => _time.GetUtcNow().ToString("o");

    void EmitEnvelope(AcpEventEnvelope env) => _writer.Write(env, ActivityClock);

    /// <summary>Daemon-authored text about the agent; it does not count as the agent being active.</summary>
    void EmitDaemonNotice(AcpEventEnvelope env) => _writer.Write(env, activity: null);

    bool EnterTerminal(int exitCode) {
        TurnState? turn;

        lock (_clockLock) {
            lock (_stateLock) {
                if (_terminal) return false;

                _terminal = true;
                _exitCode = exitCode;
                turn      = _turn;
                _turn     = null;
            }

            try {
                ActivityClock?.SetTurnInFlight(false);
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Antigravity engine: activity-clock callback threw while going terminal.");
            }
        }

        turn?.Done.TrySetResult();
        _terminalTcs.TrySetResult();

        _pendingTurns.Writer.TryComplete();
        while (_pendingTurns.Reader.TryRead(out var dropped))
            dropped.Written?.TrySetException(new InvalidOperationException("Antigravity engine runtime is terminal; this input was never delivered."));

        _transcript.Writer.TryComplete();

        return true;
    }

    /// <summary>Escape cancels the turn in flight, which then ends like any other; every other key is ignored. An
    /// Escape before the engine accepted the turn's message is held and sent once it has.</summary>
    public async Task SendSpecialKeyAsync(string key) {
        if (!string.Equals(key, "escape", StringComparison.OrdinalIgnoreCase)) {
            _logger.LogDebug("Antigravity engine runtime ignoring SendSpecialKeyAsync({Key}).", key);
            return;
        }

        TurnState?            turn;
        TaskCompletionSource? cancel = null;

        lock (_stateLock) {
            turn = _terminal ? null : _turn;
            if (turn is not null) cancel = BeginCancelLocked(turn);
        }

        if (turn is null) {
            _logger.LogDebug("Antigravity engine: no turn in flight to interrupt (cascade={CascadeId}).", _cascadeId);
            return;
        }

        if (cancel is not null) await CancelTurnAsync(turn, cancel).ConfigureAwait(false);
    }

    /// <summary>Under <see cref="_stateLock"/>. Returns the signal to complete when the caller must send the cancel
    /// itself; null when the Escape is held for acceptance or a cancel is already out.</summary>
    TaskCompletionSource? BeginCancelLocked(TurnState turn) {
        if (!turn.Accepted) {
            turn.InterruptWanted = true;
            return null;
        }

        if (turn.Interrupted) return null;

        turn.Interrupted = true;
        _cancelling      = turn;

        return turn.CancelDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A failed cancel leaves the turn running, and a later Escape may try again.</summary>
    async Task CancelTurnAsync(TurnState turn, TaskCompletionSource done) {
        try {
            using var bound = new CancellationTokenSource(CancelBound, _time);
            await _client.CancelAsync(_cascadeId, bound.Token).WaitAsync(CancelBound, _time).ConfigureAwait(false);

            lock (_stateLock) {
                turn.CancelLanded = true;
                if (_turn is { } run && run.UnderCancelOf == turn) run.CancelLanded = true;
            }

            // An IDLE that came before the cancel's reply did not end the turn, and the engine sends no other.
            if (_translator.RunStatus == IdleStatus) NoteRunStatus(IdleStatus);
        } catch (Exception ex) {
            lock (_stateLock) {
                turn.Interrupted = false;
                if (_turn is { } run && run.UnderCancelOf == turn) run.Interrupted = false;
            }

            _logger.LogDebug(ex, "Antigravity engine: interrupting the turn failed or timed out (cascade={CascadeId}).", _cascadeId);
        } finally {
            lock (_stateLock) {
                if (ReferenceEquals(_cancelling, turn)) _cancelling = null;
            }

            done.TrySetResult();
        }
    }

    public Task SendRawInputAsync(byte[] data) =>
        throw new NotSupportedException("Local-attach raw input is a PTY-only surface; the Antigravity engine runtime has no equivalent channel.");

    public void Resize(ushort cols, ushort rows) { }

    public Task RequestGracefulStopAsync() => Task.CompletedTask;

    public async Task WaitForExitAsync(TimeSpan? timeout = null) {
        if (timeout is not { } t) {
            await _terminalTcs.Task.ConfigureAwait(false);
            return;
        }

        try {
            await _terminalTcs.Task.WaitAsync(t, _time).ConfigureAwait(false);
        } catch (TimeoutException) {
            // Returns silently on timeout, per the interface.
        }
    }

    /// <summary>Idempotent. Kills the engine's process tree while the engine is alive; children an engine that
    /// already exited left behind are not reached.</summary>
    public Task TerminateAsync(TimeSpan? timeout = null) {
        var mine     = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var existing = Interlocked.CompareExchange(ref _termination, mine, null);

        if (existing is not null) return existing.Task;

        _ = TerminateCoreAsync(timeout, mine);

        return mine.Task;
    }

    async Task TerminateCoreAsync(TimeSpan? timeout, TaskCompletionSource done) {
        try {
            await TerminateOnceAsync(timeout).ConfigureAwait(false);
        } finally {
            done.TrySetResult();
        }
    }

    async Task TerminateOnceAsync(TimeSpan? timeout) {
        var engineAlive = !_proc.HasExited;
        EnterTerminal(0);

        if (engineAlive) {
            try {
                using var bound = new CancellationTokenSource(CancelBound, _time);
                await _client.CancelAsync(_cascadeId, bound.Token).WaitAsync(CancelBound, _time).ConfigureAwait(false);
            } catch (Exception ex) {
                _logger.LogDebug(ex, "Antigravity engine: cancelling the cascade failed or timed out (cascade={CascadeId}).", _cascadeId);
            }
        }

        await _ownerCts.CancelAsync().ConfigureAwait(false);

        try {
            await _proc.TerminateAsync(timeout).ConfigureAwait(false);
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Antigravity engine: killing the engine's process tree failed (pid={Pid}).", _proc.Pid);
        }
    }

    public async ValueTask DisposeAsync() {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        await TerminateAsync(JoinBound).ConfigureAwait(false);

        var joined = true;

        try {
            await Task.WhenAll(_streamTask, _turnWorkerTask).WaitAsync(JoinBound, _time).ConfigureAwait(false);
        } catch (Exception ex) {
            joined = false;
            _logger.LogDebug(ex, "Antigravity engine: the runtime's loops did not join within the dispose budget.");
        }

        // Asked before disposing the handle: a disposed process reads as exited whether or not it is.
        var engineExited = _proc.HasExited;

        try {
            await _proc.DisposeAsync().ConfigureAwait(false);
        } catch (Exception ex) {
            _logger.LogDebug(ex, "Antigravity engine: disposing the engine process failed.");
        }

        _ownerCts.Dispose();

        if (_onDisposed is null) return;

        // The callback may delete the launch home, which holds the conversation; deleting it under a live engine would
        // leave the engine writing into an unlinked path, so an unconfirmed exit leaves it for the startup sweep.
        if (!joined || !engineExited) {
            _logger.LogWarning(
                "Antigravity engine: could not confirm the engine exited (pid={Pid}, loopsJoined={Joined}); leaving its home for the startup sweep.",
                _proc.Pid, joined);

            return;
        }

        try {
            _onDisposed();
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Antigravity engine: the runtime's disposal callback failed.");
        }
    }

    static JsonElement SubscribeBody(string cascadeId) {
        using var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer)) {
            writer.WriteStartObject();
            writer.WriteString("conversationId", cascadeId);
            writer.WriteString("subscriberId", "kcap");
            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.ToArray());

        return doc.RootElement.Clone();
    }
}
