namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// Monotonic per-agent activity clock. One instance per launch — a
/// relaunch gets a fresh one — fed by PTY output chunks, ACP transcript envelopes, ACP turn
/// start/end, Antigravity's and Pi's own <c>agentActivity</c>-flagged advances, two independent
/// <c>LocalPermissionBridge</c> reviewer tool-call-hit sites, and (round-dispatch grace) a
/// successfully delivered <c>SendInput</c> — see <see cref="AgentOrchestrator.DeliverInputAsync"/>.
///
/// <para>READS are lock-guarded, not just writes: the sources above run on independent threads (a PTY
/// read loop, an ACP connection's read thread, an HTTP listener), and an unguarded property read can
/// race a source's non-atomic multi-field update. Channel/queue happens-before does not cover it.</para>
///
/// <para>Every duration comes from <see cref="TimeProvider.GetTimestamp"/>/<see cref="TimeProvider.GetElapsedTime(long)"/>,
/// NEVER <see cref="TimeProvider.GetUtcNow"/> or a <see cref="DateTime"/> delta — a wall-clock step
/// (NTP, DST, a debugger pause) must not change <see cref="IdleForMs"/>, which is what makes a status
/// report a proof rather than a snapshot.</para>
/// </summary>
/// <param name="initialSeq">Where a resumed agent's sequence continues from.</param>
/// <param name="priorAgeMs">The age a resumed agent had already reached.</param>
internal sealed class AgentActivityClock(TimeProvider time, ulong initialSeq = 1, ulong priorAgeMs = 0) {
    readonly Lock _gate = new();

    // Captured once at construction, on the same monotonic axis as _lastAdvanceTimestamp — never
    // re-read or reset. Backs AgeMs, the reaper's TTL input.
    readonly long _spawnTimestamp       = time.GetTimestamp();
    long    _lastAdvanceTimestamp = time.GetTimestamp();
    // Mode changes still prove that the process is alive, but do not extend a task's quiet
    // window. Keep turn evidence separate from the liveness timestamp the reviewer reaper reads.
    long    _lastTurnActivityTimestamp = time.GetTimestamp();
    ulong   _activitySeq = initialSeq;
    bool    _turnInFlight;
    bool    _awaitingInput;
    // Set when the wait came from silence rather than a turn end, so the next output can clear
    // it. A hook verdict clears the bit and then owns the flag.
    bool    _silenceWait;
    long?   _viewerInputAt;
    // A relayed prompt submit or tool call with no turn end since. Output and a cleared wait also
    // describe an idle prompt, so this is a PTY vendor's only proof a turn is running.
    bool    _hookTurn;
    // A subagent the daemon cannot count, a Codex child, used a tool since the agent's own last turn end.
    bool    _uncountedSubagentWork;
    ulong   _turnAttestations;
    ulong   _waitGeneration;
    // When the flag last became false. Silence is measured from here as well as from the last
    // output: a key that clears the wait must not be undone by the idle time already elapsed.
    long    _notAwaitingSince = time.GetTimestamp();
    // When the flag last went from true to false. Unlike _notAwaitingSince, a repeated "not
    // waiting" verdict mid-turn (every pre-tool-use hook) must not move it.
    long    _workingSince = time.GetTimestamp();
    // UTC ticks of the latest real turn evidence: a runtime's turn start or a hook's prompt submit or tool call. A key
    // that clears the wait or output after a silence wait is not one. Zero before the first.
    long    _lastTurnStartedUtcTicks;
    string? _launchStage;

    /// <summary>UTC ticks of the latest turn start the runtime or a hook attested, on the wall clock a session end is
    /// stamped with, so a soft end can be compared with it. Zero before the first.</summary>
    public long LastTurnStartedUtcTicks {
        get {
            lock (_gate) return _lastTurnStartedUtcTicks;
        }
    }

    /// <summary>Starts at 1 on spawn — a freshly-launched agent is never "already idle"; the
    /// daemon's own first report always shows real activity, never a zero-evidence agent.</summary>
    public ulong ActivitySeq {
        get { lock (_gate) return _activitySeq; }
    }

    /// <summary>ACP turn gate held (PTY agents: always false — their output IS the activity signal, so
    /// no separate turn-gate concept applies to them).</summary>
    public bool TurnInFlight {
        get { lock (_gate) return _turnInFlight; }
    }

    /// <summary>The agent finished a turn and nothing has been handed to it since — the state a
    /// user surface renders as "waiting for you". Set on the turn gate's falling edge and by the
    /// hook relay of a PTY vendor's Stop; cleared on the rising edge, on a delivered input, and by
    /// the relay of a prompt submit or tool call. Deliberately NOT activity: a flip never moves
    /// <see cref="ActivitySeq"/> or <see cref="IdleForMs"/>, which the reaper reads.</summary>
    public bool AwaitingInput {
        get { lock (_gate) return _awaitingInput; }
    }

    /// <summary>Waiting because the terminal fell quiet with no turn end reported, as when Claude is
    /// interrupted before it answers and fires no Stop.</summary>
    public bool TurnEndedQuietly {
        get { lock (_gate) return _silenceWait; }
    }

    /// <summary>Waiting, with every reported subagent known to have stopped and no uncounted one working since the
    /// turn ended. A turn's end says nothing about a background subagent, and stopping the agent kills it, so only this
    /// means a stop interrupts no work.</summary>
    public bool NothingInFlight {
        get { lock (_gate) return NothingInFlightLocked(); }
    }

    /// <summary>Fires outside <see cref="_gate"/> on every genuine <see cref="AwaitingInput"/>
    /// change, with the new value.</summary>
    public Action<bool>? OnAwaitingInputChanged { get; set; }

    /// <summary>Fires outside <see cref="_gate"/> when <see cref="NothingInFlight"/> changes and
    /// <see cref="AwaitingInput"/> does not; an age retirement never does, since the id stays unsettled.</summary>
    public Action? OnSubagentsSettledChanged { get; set; }

    /// <summary>Positive evidence that a turn is running now: the ACP turn gate held, or a PTY
    /// vendor's relayed prompt submit or tool call with no turn end or quiet mark since. False
    /// means unproven, not idle: a delivered input or a keyed submit never sets it, because a
    /// submit that starts no turn (a local slash command) looks the same.</summary>
    public bool TurnAttested {
        get { lock (_gate) return _turnInFlight || _hookTurn; }
    }

    /// <summary>Fires outside <see cref="_gate"/> on every genuine <see cref="TurnAttested"/> change.</summary>
    public Action? OnTurnAttestedChanged { get; set; }

    /// <summary>Counts every signal that attests a turn, whether or not it moved
    /// <see cref="TurnAttested"/>. That flag stays set until a turn end or quiet mark clears it, so a
    /// delivery that must know whether its own input started a turn samples this before writing and
    /// counts only a later signal.</summary>
    public ulong TurnAttestations {
        get { lock (_gate) return _turnAttestations; }
    }

    /// <summary>Counts every observed turn end, whether or not it moved the flag: a PTY vendor
    /// relays only Stop, so a wait nothing cleared sees the next turn end as a second Stop with the
    /// flag already true. A delivery samples it before writing and clears through
    /// <see cref="ClearAwaitingInputSince"/>, so a turn that ends while the write is still in
    /// flight — Codex can complete a turn before the send that started it returns, and a PTY submit
    /// spray runs for seconds — keeps the wait it began.</summary>
    public ulong WaitGeneration {
        get { lock (_gate) return _waitGeneration; }
    }

    /// <summary><c>Starting</c>-only stage stamp (spawned/initialized/session_created/model_set, per
    /// the ACP handshake); null once the agent reaches Running. Deliberately excluded from the
    /// wire's "steady-state capable" group — its absence must never look like a lost capability.</summary>
    public string? LaunchStage {
        get { lock (_gate) return _launchStage; }
    }

    /// <summary>Fires the out-of-cycle status report. Invoked OUTSIDE <see cref="_gate"/>,
    /// exactly once per GENUINE <see cref="SetLaunchStage"/> transition — never on a same-value re-set,
    /// and never from the other mutators; at most 4 per launch, so no cadence concern. Settable
    /// post-construction because the clock exists before the runtime that stamps stages does.</summary>
    public Action? OnLaunchStageChanged { get; set; }

    /// <summary>Monotonic elapsed time since the last <see cref="Advance"/>, sampled fresh on every
    /// read — never a value stamped once and reused. The confirmed-idle rule depends on that:
    /// a status report attests silence measured AT report creation.</summary>
    public ulong IdleForMs {
        get {
            lock (_gate) {
                var elapsed = time.GetElapsedTime(_lastAdvanceTimestamp);

                return elapsed <= TimeSpan.Zero ? 0UL : (ulong) elapsed.TotalMilliseconds;
            }
        }
    }

    /// <summary>Monotonic elapsed time since this clock was constructed — never reset by any mutator,
    /// unlike <see cref="IdleForMs"/>. Backs the legacy absolute-lifetime backstop
    /// (<see cref="Capacitor.Cli.Daemon.DaemonConfig.ReviewerMaxLifetime"/>) on the same monotonic
    /// domain as everything else here.</summary>
    public ulong AgeMs {
        get {
            lock (_gate) {
                return priorAgeMs + Elapsed(_spawnTimestamp);
            }
        }
    }

    /// <summary>All four observables read under ONE lock acquisition, so they describe the same
    /// instant. The individual properties above cannot give that: each takes and releases
    /// <see cref="_gate"/> on its own, so a reader sampling several of them can interleave with an
    /// <see cref="Advance"/> between any two and act on a mixture of before- and after-states. The
    /// reviewer reaper depends on exactly that atomicity — it decides from the idle/age/turn fields and
    /// fences its later claim on <see cref="ActivitySeq"/>, and a seq belonging to a different instant
    /// than the idle it was selected on is precisely the stale evidence the fence exists to reject.
    /// </summary>
    public ActivitySnapshot Snapshot() {
        lock (_gate) {
            return new ActivitySnapshot(
                _activitySeq, Elapsed(_lastAdvanceTimestamp), priorAgeMs + Elapsed(_spawnTimestamp), _turnInFlight);
        }
    }

    // Caller must hold _gate. Same clamp the IdleForMs/AgeMs properties apply.
    ulong Elapsed(long since) {
        var elapsed = time.GetElapsedTime(since);

        return elapsed <= TimeSpan.Zero ? 0UL : (ulong) elapsed.TotalMilliseconds;
    }

    /// <summary>A PTY vendor rewrites its status line about once a second for the whole turn, so
    /// several seconds with no output is the turn having ended.</summary>
    internal static readonly TimeSpan QuietTurn = TimeSpan.FromSeconds(8);

    // A viewer's resize, scroll or pointer move makes the agent repaint, in several PTY chunks.
    // Only a silence-based idle verdict is protected, and only briefly after each input: sustained
    // output must still recover a missed turn-start hook. Input is recorded whether or not a wait
    // exists yet, since the quiet deadline can fall between the input and its repaint.
    internal static readonly TimeSpan TerminalRedrawGrace = TimeSpan.FromSeconds(1);

    /// <summary>A viewer resized the terminal or sent input that submits nothing (a wheel or
    /// pointer report, a keystroke before Enter). Call before the bytes reach the PTY.</summary>
    public void NoteViewerInput() {
        lock (_gate) {
            _viewerInputAt = time.GetTimestamp();
        }
    }

    /// <summary>How long the agent has been working: since its wait last cleared, or since spawn.
    /// Null while it is waiting.</summary>
    public TimeSpan? WorkingFor {
        get {
            lock (_gate) return _awaitingInput ? null : TimeSpan.FromMilliseconds((long) Elapsed(_workingSince));
        }
    }

    /// <summary>All PTY output proves liveness. Only text can start a turn or extend its quiet
    /// window; mode negotiation and cursor housekeeping cannot. A repaint answering viewer input
    /// is not a turn either. Explicit input and turn signals use their ordinary paths.</summary>
    public void AdvanceTerminalOutput(bool hasVisibleText) {
        bool cleared;
        lock (_gate) {
            var redraw = _viewerInputAt is { } input && time.GetElapsedTime(input) < TerminalRedrawGrace;
            cleared = hasVisibleText && !redraw && ClearSilenceLocked();
            AdvanceLocked(turnActivity: hasVisibleText);
        }
        if (cleared) OnAwaitingInputChanged?.Invoke(false);
    }

    /// <summary>Records explicit activity: bumps <see cref="ActivitySeq"/> and resets the idle
    /// window to zero from this instant. Clears a silence wait immediately; PTY bytes instead use
    /// <see cref="AdvanceTerminalOutput"/> so viewer-driven repaints cannot start a turn.</summary>
    public void Advance() {
        bool cleared;
        lock (_gate) {
            cleared = ClearSilenceLocked();
            AdvanceLocked();
        }
        if (cleared) OnAwaitingInputChanged?.Invoke(false);
    }

    /// <summary>How long until <see cref="TryMarkQuiet"/> could succeed, or null when this clock
    /// is not a silence candidate (already waiting, a turn gate held, or a live subagent).</summary>
    public TimeSpan? QuietDue(TimeSpan quiet) {
        lock (_gate) return DueLocked(quiet);
    }

    /// <summary>The turn ended without a stop notice sticking: no output and no live subagent for
    /// <paramref name="quiet"/>. A later <see cref="Advance"/> clears it; a hook verdict replaces it.</summary>
    public bool TryMarkQuiet(TimeSpan quiet) {
        bool attestedChanged;
        lock (_gate) {
            if (DueLocked(quiet) is not { } due || due > TimeSpan.Zero) return false;
            attestedChanged = _hookTurn;
            _silenceWait   = true;
            _awaitingInput = true;
            _hookTurn      = false;
            _waitGeneration++;
        }
        if (attestedChanged) OnTurnAttestedChanged?.Invoke();
        return true;
    }

    // Caller must hold _gate. Null when silence must not be applied.
    TimeSpan? DueLocked(TimeSpan quiet) {
        if (_awaitingInput || _turnInFlight || _silenceWait) return null;
        if (CountLiveLocked() > 0) return null;
        var idleLeft = quiet - TimeSpan.FromMilliseconds((long)Elapsed(_lastTurnActivityTimestamp));
        var sinceLeft = quiet - TimeSpan.FromMilliseconds((long)Elapsed(_notAwaitingSince));
        var due = idleLeft > sinceLeft ? idleLeft : sinceLeft;
        return due <= TimeSpan.Zero ? TimeSpan.Zero : due;
    }

    // Caller must hold _gate.
    int CountLiveLocked() {
        if (!_subagentsReported) return 0;
        var live = 0;
        foreach (var record in _subagents.Values) if (record.Live) live++;
        return live;
    }

    // Caller must hold _gate. True when a silence wait was cleared so the caller can notify.
    bool ClearSilenceLocked() {
        if (!_silenceWait) return false;
        _silenceWait       = false;
        _awaitingInput     = false;
        _notAwaitingSince  = time.GetTimestamp();
        _workingSince      = _notAwaitingSince;
        return true;
    }

    /// <summary>Fired on the turn's FALLING edge only (in-flight true → false) — the moment the
    /// server needs an out-of-cycle report, since idleness starts here and the next periodic tick is
    /// up to 60s away. A turn start needs no report of its own: the delivered input already fires one.</summary>
    public Action? OnTurnEnded { get; set; }

    /// <summary>Turn start/end — also counts as activity, independent of accompanying envelope
    /// traffic.</summary>
    public void SetTurnInFlight(bool value) {
        bool ended, awaitingChanged, attestedChanged, settledChanged;
        lock (_gate) {
            var settled = NothingInFlightLocked();
            var attested = _turnInFlight || _hookTurn;
            ended = _turnInFlight && !value;
            _turnInFlight = value;
            // Only a genuine falling edge means a turn finished; a gate cleared without ever being
            // held (a runtime going terminal) says nothing about waiting.
            var awaiting = value ? false : ended || _awaitingInput;
            _silenceWait = false;
            awaitingChanged = awaiting != _awaitingInput;
            if (ended) {
                _waitGeneration++;
                _uncountedSubagentWork = false;
            }
            if (value) {
                _turnAttestations++;
                _lastTurnStartedUtcTicks = time.GetUtcNow().UtcTicks;
            }
            if (!awaiting) _notAwaitingSince = time.GetTimestamp();
            if (_awaitingInput && !awaiting) _workingSince = _notAwaitingSince;
            _awaitingInput = awaiting;
            _hookTurn = false;
            attestedChanged = attested != value;
            settledChanged = !awaitingChanged && NothingInFlightLocked() != settled;
            AdvanceLocked();
        }
        // Outside the lock, same rule as OnLaunchStageChanged: the callback's send reads this
        // clock's own (independently guarded) properties.
        if (ended) OnTurnEnded?.Invoke();
        if (awaitingChanged) OnAwaitingInputChanged?.Invoke(!value);
        else if (settledChanged) OnSubagentsSettledChanged?.Invoke();
        if (attestedChanged) OnTurnAttestedChanged?.Invoke();
    }

    /// <summary>A PTY vendor's relayed hook verdict: Stop is true, a prompt submit or tool call
    /// false. Moves the wait and <see cref="TurnAttested"/> alone — see <see cref="AwaitingInput"/>.</summary>
    public void SetAwaitingInput(bool value) {
        bool changed, attestedChanged, settledChanged;
        lock (_gate) {
            var settled = NothingInFlightLocked();
            // A hook verdict replaces a silence wait, so later output cannot clear a real stop.
            _silenceWait = false;
            changed = _awaitingInput != value;
            attestedChanged = !_turnInFlight && _hookTurn == value;
            if (value) {
                _waitGeneration++;
                _uncountedSubagentWork = false;
            } else {
                _turnAttestations++;
                _lastTurnStartedUtcTicks = time.GetUtcNow().UtcTicks;
                _notAwaitingSince = time.GetTimestamp();
                if (changed) _workingSince = _notAwaitingSince;
            }
            _awaitingInput = value;
            _hookTurn = !value;
            settledChanged = !changed && NothingInFlightLocked() != settled;
        }
        if (changed) OnAwaitingInputChanged?.Invoke(value);
        else if (settledChanged) OnSubagentsSettledChanged?.Invoke();
        if (attestedChanged) OnTurnAttestedChanged?.Invoke();
    }

    /// <summary>A subagent the daemon cannot count, such as a Codex child, used a tool. Stopping the agent would kill it,
    /// so this holds <see cref="NothingInFlight"/> until the agent's own next turn end. The wait it leaves alone: a
    /// waiting agent still reads idle and takes a message.</summary>
    public void NoteUncountedSubagentWork() => WithSettledChange(() => _uncountedSubagentWork = true);

    /// <summary>Clears the wait a delivery answered, unless a newer one began since the caller
    /// sampled <see cref="WaitGeneration"/> — that one is the agent's latest word.</summary>
    public void ClearAwaitingInputSince(ulong sampledGeneration) {
        lock (_gate) {
            if (!_awaitingInput || _waitGeneration != sampledGeneration) return;
            _silenceWait      = false;
            _awaitingInput    = false;
            _notAwaitingSince = time.GetTimestamp();
            _workingSince     = _notAwaitingSince;
        }
        OnAwaitingInputChanged?.Invoke(false);
    }

    /// <summary>A subagent id the hooks have reported: whether its last report said alive, the
    /// monotonic instant that report arrived, and the <c>sent_at</c> it carried.</summary>
    sealed class SubagentRecord {
        public bool Live;
        public long ReportedTimestamp;
        public long SentAtMs;
    }

    readonly Dictionary<string, SubagentRecord> _subagents = new(StringComparer.Ordinal);
    // Ids retired for age with no stop, each with its last report's stamp: the record that held it is gone, and
    // a stop stamped earlier belongs to an earlier run. Hooks are a child's only sign of life, so one inside a long
    // tool call ages out while it runs. A stop that was really lost costs one unneeded nudge; a running child read
    // as finished dies with the agent and nothing picks its work up.
    readonly Dictionary<string, long> _unsettledSubagents = new(StringComparer.Ordinal);
    bool _subagentsReported;

    /// <summary>A live id unreported this long is retired by <see cref="TakeSubagentExpiries"/>:
    /// a SubagentStop is not guaranteed, so a lost one costs at most this much stale count.</summary>
    internal static readonly TimeSpan SubagentLiveness = TimeSpan.FromMinutes(10);

    /// <summary>How long, on the monotonic clock, a report's <c>sent_at</c> is compared against
    /// later ones. Hooks and daemon read one wall clock, so a step misleads the comparison; past
    /// this the next report for the id is taken on its freshness alone.</summary>
    internal static readonly TimeSpan SubagentStampRetention = TimeSpan.FromMinutes(10);

    /// <summary>A live report stamped this soon after its id's stop is the start hook scheduled
    /// after its own stop hook (both run asynchronously), not a resume.</summary>
    internal static readonly TimeSpan SubagentRestartWindow = TimeSpan.FromSeconds(30);

    /// <summary>Null until the first subagent report of either kind, then the number of ids
    /// reported alive and not since stopped or retired. No age filter at read time: the count
    /// moves only through <see cref="SubagentSeen"/>, <see cref="SubagentStopped"/> and
    /// <see cref="TakeSubagentExpiries"/>, each of which reports its change to the caller, so a
    /// published snapshot and the report that settles an id can never disagree unannounced.</summary>
    public int? LiveSubagents {
        get {
            lock (_gate) {
                if (!_subagentsReported) return null;
                var live = 0;
                foreach (var record in _subagents.Values) if (record.Live) live++;
                return live;
            }
        }
    }

    /// <summary>A hook reported the id alive. Returns whether the live set changed. Dropped when
    /// stamped earlier than the latest report applied to the id, or within
    /// <see cref="SubagentRestartWindow"/> after the id's stop, while that stamp is honoured.
    /// Raises no announcing callback: the orchestrator reschedules expiry before it announces.</summary>
    public bool SubagentSeen(string id, long sentAtMs) =>
        WithSettledChange(() => SubagentSeenLocked(id, sentAtMs));

    // Caller must hold _gate.
    bool SubagentSeenLocked(string id, long sentAtMs) {
        _subagentsReported = true;
        var now = time.GetTimestamp();

        if (!_subagents.TryGetValue(id, out var record)) {
            _subagents[id] = new SubagentRecord { Live = true, ReportedTimestamp = now, SentAtMs = sentAtMs };
            return true;
        }

        if (StampHonoured(record)) {
            if (sentAtMs < record.SentAtMs) return false;
            if (!record.Live && sentAtMs - record.SentAtMs <= SubagentRestartWindow.TotalMilliseconds) return false;
        }

        var added = !record.Live;
        record.Live = true;
        record.ReportedTimestamp = now;
        record.SentAtMs = sentAtMs;
        return added;
    }

    /// <summary>A hook reported the id gone. Returns whether the live set changed or this was the
    /// first report. A stop for an id already stopped changes nothing, the stamp included; one
    /// stamped earlier than a later live report is the overtaken stop of a resumed run.</summary>
    public bool SubagentStopped(string id, long sentAtMs) =>
        WithSettledChange(() => SubagentStoppedLocked(id, sentAtMs));

    // Caller must hold _gate.
    bool SubagentStoppedLocked(string id, long sentAtMs) {
        var first = !_subagentsReported;
        _subagentsReported = true;
        if (_unsettledSubagents.TryGetValue(id, out var lastReport) && sentAtMs >= lastReport) _unsettledSubagents.Remove(id);
        var now = time.GetTimestamp();

        if (!_subagents.TryGetValue(id, out var record)) {
            _subagents[id] = new SubagentRecord { Live = false, ReportedTimestamp = now, SentAtMs = sentAtMs };
            return first;
        }

        if (!record.Live) return false;
        if (StampHonoured(record) && sentAtMs < record.SentAtMs) return false;

        record.Live = false;
        record.ReportedTimestamp = now;
        record.SentAtMs = sentAtMs;
        return true;
    }

    /// <summary>The only place an id is retired for age. At one instant under the gate: retires
    /// every live id unreported for <see cref="SubagentLiveness"/>, drops stop records past
    /// <see cref="SubagentStampRetention"/>, and reports both what it retired and when the oldest
    /// survivor falls due.</summary>
    public SubagentExpiry TakeSubagentExpiries() {
        lock (_gate) {
            var retired = false;
            TimeSpan? next = null;
            List<string>? gone = null;

            foreach (var (id, record) in _subagents) {
                var age = time.GetElapsedTime(record.ReportedTimestamp);
                if (record.Live && age < SubagentLiveness) {
                    var due = SubagentLiveness - age;
                    if (next is null || due < next) next = due;
                    continue;
                }
                if (record.Live) {
                    retired = true;
                    _unsettledSubagents[id] = record.SentAtMs;
                } else if (age < SubagentStampRetention) continue;
                (gone ??= []).Add(id);
            }

            if (gone is not null) foreach (var id in gone) _subagents.Remove(id);

            return new SubagentExpiry(retired, next);
        }
    }

    T WithSettledChange<T>(Func<T> apply) {
        T result;
        bool changed;
        lock (_gate) {
            var before = NothingInFlightLocked();
            result = apply();
            changed = NothingInFlightLocked() != before;
        }
        if (changed) OnSubagentsSettledChanged?.Invoke();
        return result;
    }

    // Caller must hold _gate.
    bool NothingInFlightLocked() =>
        _awaitingInput && !_uncountedSubagentWork && CountLiveLocked() == 0 && _unsettledSubagents.Count == 0;

    // Caller must hold _gate.
    bool StampHonoured(SubagentRecord record) =>
        time.GetElapsedTime(record.ReportedTimestamp) < SubagentStampRetention;

    /// <summary>A handshake stage transition (spawned → initialized → session_created → model_set) —
    /// also counts as activity. The out-of-cycle report it fires is what keeps the worst evidence gap
    /// inside the server's rolling registration deadline.</summary>
    public void SetLaunchStage(string stage) {
        bool changed;
        lock (_gate) {
            changed = _launchStage != stage;
            _launchStage = stage;
            AdvanceLocked();
        }
        // Outside the lock: the callback's send reads this clock's own (independently guarded)
        // properties, so holding _gate across it would deadlock a callback that reads back in.
        if (changed) OnLaunchStageChanged?.Invoke();
    }

    /// <summary>Clears the stage stamp once the agent reaches Running — its absence from then on is
    /// the steady-state, not a missing capability.</summary>
    public void ClearLaunchStage() {
        lock (_gate) {
            _launchStage = null;
            AdvanceLocked();
        }
    }

    // Caller must hold _gate.
    void AdvanceLocked(bool turnActivity = true) {
        _activitySeq++;
        _lastAdvanceTimestamp = time.GetTimestamp();
        if (turnActivity) _lastTurnActivityTimestamp = _lastAdvanceTimestamp;
    }
}

/// <summary>One <see cref="AgentActivityClock"/> reading — all four fields from the same instant.
/// See <see cref="AgentActivityClock.Snapshot"/> for why sampling the properties separately is not
/// equivalent.</summary>
internal readonly record struct ActivitySnapshot(
    ulong ActivitySeq, ulong IdleForMs, ulong AgeMs, bool TurnInFlight);
