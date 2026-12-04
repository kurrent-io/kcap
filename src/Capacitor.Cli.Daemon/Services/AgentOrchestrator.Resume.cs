using System.Collections.Concurrent;
using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Continuation;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.GroupChats;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Resume;
using Capacitor.Cli.Core.SharedWorkspaces;
using Capacitor.Cli.Core.WorkItems;
using Capacitor.Cli.Daemon.Harness.Claude;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Services;

/// The resume ledger: one durable entry per interactive agent, and per flow participant whose vendor can
/// reopen its reviewer session, written at launch, rewritten as its session ids are learned, deleted at a
/// normal end. Participants' entries live in their own store, which a daemon that cannot resume them
/// never reads.
internal partial class AgentOrchestrator {
    /// The transport an entry records before its runtime exists: a value no factory maps, so a resume
    /// of such an entry takes the daemon's own route. The rewrite from the live instance replaces it.
    const string PreStartTransport = "pending";

    readonly Lock _ledgerLock = new();

    internal ResumeLedgerStore? ResumeLedger { get; }

    internal ResumeLedgerStore? ParticipantLedger { get; }

    /// <summary>The ids whose entries this daemon wrote and has not deleted: one missing from disk was removed by another
    /// process.</summary>
    readonly ConcurrentDictionary<string, byte> _entriesWritten = new(StringComparer.Ordinal);

    /// <summary>The ids whose entries are in <see cref="ParticipantLedger"/>.</summary>
    readonly ConcurrentDictionary<string, byte> _participantEntries = new(StringComparer.Ordinal);

    ResumeLedgerStore? StoreFor(string agentId) =>
        _participantEntries.ContainsKey(agentId) ? ParticipantLedger : ResumeLedger;

    static bool IsInteractive(AgentInstance a) => a.Kind == LaunchKind.Default;

    /// <summary>A flow participant a successor can resume in place. A Codex app-server reviewer parks
    /// instead, and a private one has no flow to continue.</summary>
    bool IsResumableParticipant(AgentInstance a) =>
        a is { Kind: LaunchKind.ReviewFlow, IsPrivate: false } && !IsResumableReviewer(a)
     && _runtimeFactories.TryGetValue(a.Vendor, out var factory)
     && factory.SupportsReviewerRestartResume(a.ResumeTransport, a.Work);

    bool IsLedgered(AgentInstance a) => IsInteractive(a) || IsResumableParticipant(a);

    int _launchesInAdmission;

    /// Launches the fence has admitted whose ledger entry is not yet written; a restart in that
    /// window would lose the agent.
    internal int LaunchesInAdmission => Volatile.Read(ref _launchesInAdmission);

    /// Non-interactive agents (flow participants) in the middle of a turn.
    internal int FlowParticipantsMidRound =>
        _agents.Values.Count(a => !IsInteractive(a) && a.Status is "Starting" or "Running" && a.ActivityClock.TurnInFlight);

    /// True when no live interactive agent has anything in flight, so a restart interrupts no work.
    internal bool InteractiveAgentsAtTurnBoundary =>
        _agents.Values.Where(a => IsInteractive(a) && a.Status is "Starting" or "Running").All(a => a.ActivityClock.NothingInFlight);

    LaunchHold BeginLaunchHold() {
        Interlocked.Increment(ref _launchesInAdmission);

        return new LaunchHold(this);
    }

    /// Releases its admission count exactly once, however many times it is disposed.
    sealed class LaunchHold(AgentOrchestrator owner) : IDisposable {
        int _released;

        public void Dispose() {
            if (Interlocked.Exchange(ref _released, 1) == 0) Interlocked.Decrement(ref owner._launchesInAdmission);
        }
    }

    /// <summary>One resume in flight, keyed by its entry's agent id. A stop of that id or an end-agents
    /// shutdown withdraws it: it then publishes no agent and writes no entry.</summary>
    sealed class ResumeAttempt(CancellationToken outer, SemaphoreSlim lane) : IDisposable {
        readonly CancellationTokenSource _cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        int _laneHeld = 1;

        /// <summary>Read and set under the ledger lock.</summary>
        public bool Withdrawn { get; set; }

        /// <summary>Withdrawn by a stop, which leaves the entry's worktree and attachments to the attempt's
        /// end. Read and set under the ledger lock.</summary>
        public bool Discarded { get; set; }

        public CancellationToken Token => _cts.Token;

        /// <summary>Gives the attempt's lane slot back, once: the agent counts as back as soon as it publishes, so its
        /// readiness window does not hold a slot another kept agent waits on.</summary>
        public void ReleaseLane() {
            if (Interlocked.Exchange(ref _laneHeld, 0) == 1) lane.Release();
        }

        /// <summary>Called outside the ledger lock: cancellation runs its callbacks inline.</summary>
        public void Cancel() {
            try {
                _cts.Cancel();
            } catch (ObjectDisposedException) {
                // The attempt finished first.
            }
        }

        public void Dispose() => _cts.Dispose();
    }

    internal static readonly byte[] RestartMarker = "\r\n── kcap daemon restarted; session resumed ──\r\n"u8.ToArray();

    internal ShutdownIntent ShutdownIntent { get; set; } = ShutdownIntent.KeepAgents;

    /// Slices a replayed ring so the buffer evicts it gradually rather than whole on the next chunk.
    const int RingReplaySlice = 64 * 1024;

    const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// Grace for a shutdown stop, graceful request and exit together. Five seconds, then a one-second
    /// SIGTERM, keeps a keep-agents shutdown, whose stops and parks all run at once, well inside
    /// launchd's 20-second exit budget.
    internal TimeSpan ShutdownStopGrace { get; set; } = TimeSpan.FromSeconds(5);

    static readonly TimeSpan ShutdownTerminateGrace = TimeSpan.FromSeconds(1);

    /// Stops an interactive agent so a successor daemon can resume it, leaving its ledger entry
    /// <see cref="ResumeState.Resuming"/> (or <see cref="ResumeState.Interrupted"/>, for an operator's resume) and its
    /// terminal ring on disk. An agent with no readable entry has nothing to resume from and is left to the ordinary shutdown.
    internal async Task PrepareForResumeAsync(AgentInstance agent, CancellationToken ct) {
        if (!TryMarkResuming(agent)) return;

        byte[] ring;

        lock (agent.SinksLock) {
            foreach (var sink in agent.LocalSinks) (sink as LocalSocketSink)?.Complete();
            agent.LocalSinks.Clear();
            ring = agent.OutputBuffer.Snapshot();
        }

        if (agent.CloudSink is { } cloud) {
            try {
                await cloud.StopAsync(TimeSpan.Zero);
            } catch (Exception ex) {
                LogCloudSinkStopFailed(ex, agent.Id);
            }
        }

        TryWriteRing(agent.Id, ring);

        // The vendor saves its session on a graceful exit; a resume reopens what it saved.
        try {
            await AwaitGracefulExitAsync(agent, ShutdownStopGrace, ct);
        } catch (Exception ex) {
            LogGracefulExitFailed(ex, agent.Id);
        }

        await agent.Runtime.TerminateAsync(ShutdownTerminateGrace);
    }

    /// Asks for a graceful exit and waits for it, request and exit together within
    /// <paramref name="grace"/>. A request that has not returned by then is abandoned, not awaited:
    /// a PTY write to a child that stopped reading never returns until the terminate after it.
    async Task AwaitGracefulExitAsync(AgentInstance agent, TimeSpan grace, CancellationToken ct) {
        var started  = _time.GetTimestamp();
        var graceful = Task.CompletedTask;

        try {
            graceful = agent.Runtime.RequestGracefulStopAsync();
            await graceful.WaitAsync(grace, _time, ct);
        } catch {
            if (!graceful.IsCompleted) ObserveAbandonedGracefulStop(graceful, agent.Id);
            throw;
        }

        var remaining = grace - _time.GetElapsedTime(started);
        if (remaining > TimeSpan.Zero) await agent.Runtime.WaitForExitAsync(remaining);
    }

    /// Appends a predecessor's ring, at most <see cref="TerminalOutputBuffer.MaxBytes"/> of its tail,
    /// then <see cref="RestartMarker"/>.
    internal static void ReplayRing(AgentInstance agent, byte[] ring) {
        var tail = ring.AsSpan(Math.Max(0, ring.Length - TerminalOutputBuffer.MaxBytes));

        for (var offset = 0; offset < tail.Length; offset += RingReplaySlice)
            agent.OutputBuffer.Append(tail.Slice(offset, Math.Min(RingReplaySlice, tail.Length - offset)).ToArray());

        agent.OutputBuffer.Append(RestartMarker);
    }

    /// The per-agent shutdown step. Under <see cref="ShutdownIntent.KeepAgents"/> interactive agents
    /// stop for resume and resumable reviewers park; everything else is terminated. Every agent stops
    /// at once, so the total is one agent's stop however many run, and a park's durable ack goes out
    /// at the start of the exit budget.
    async Task StopAgentsForShutdownAsync(IReadOnlyList<AgentInstance> live) {
        // _shutdownCts is already cancelled here, so the parks run on their own budget.
        using var parkBudget = new CancellationTokenSource(ShutdownReportBudget, _time);
        var       keep       = ShutdownIntent == ShutdownIntent.KeepAgents;

        if (!keep) {
            WithdrawRecoveryForEndAgents();
            foreach (var agent in live) KeepGroupParticipantSession(agent);
        }

        await Task.WhenAll(live.Select(agent =>
            !keep                      ? TerminateForShutdownAsync(agent)
          : IsResumableReviewer(agent) ? ParkForShutdownAsync(agent, parkBudget.Token)
          : IsLedgered(agent)          ? PrepareForShutdownResumeAsync(agent)
          :                              NotKept(agent, KeepStopReport.NotResumable)));

        if (keep) WriteKeepStopReport();
    }

    /// <summary>The agents this keep-agents shutdown ends, and why; read by the command that asked for the stop.</summary>
    readonly ConcurrentDictionary<string, UnkeptAgent> _unkept = new(StringComparer.Ordinal);

    void RecordUnkept(AgentInstance agent, string reason) =>
        _unkept[agent.Id] = new UnkeptAgent(agent.Id, agent.ResolvedTitle ?? agent.Title, reason);

    Task NotKept(AgentInstance agent, string reason) {
        RecordUnkept(agent, reason);

        return TerminateForShutdownAsync(agent);
    }

    void WriteKeepStopReport() {
        try {
            KeepStopReport.Write(_config.Store, _config.Name, [.. _unkept.Values.OrderBy(a => a.AgentId, StringComparer.Ordinal)]);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            LogCleanupStepFailed(ex, "writing the keep-stop report", "*");
        }
    }

    /// <summary>An end-agents shutdown still keeps a group participant's session when its vendor resumes in place: the group
    /// relaunches the participant into that session, and a source claim refuses a session that has ended.</summary>
    void KeepGroupParticipantSession(AgentInstance agent) {
        if (agent.ContextServer is null || agent.IsPrivate || !ResumesInPlace(agent.Vendor)) return;

        lock (_ledgerLock) {
            if (agent.StopRequested || agent.PendingEndReason != "agent_exited") return;

            agent.PendingEndReason = StoppedKeepingSessionReason;
            agent.StopDetail       = KeptSessionStopDetail;
        }
    }

    /// <summary>An end-agents shutdown ends what recovery holds too: every live agent loses its pending
    /// resume, so its teardown removes its entry and worktree, and every queued or in-flight resume is
    /// withdrawn with its entry, ring, attachments and vendor resume state. Their worktrees are left to the
    /// next boot's sweep: removing one runs git, which the shutdown's exit budget cannot wait for.</summary>
    void WithdrawRecoveryForEndAgents() {
        List<ResumeAttempt>                      withdrawn = [];
        List<(ResumeLedgerEntry Entry, bool InFlight)> ended = [];

        lock (_ledgerLock) {
            foreach (var agent in _agents.Values) {
                agent.ResumePending   = false;
                agent.KeptInterrupted = false;
            }

            foreach (var agentId in _resumeCandidates.Keys.Concat(_resumeAttempts.Keys).Distinct(StringComparer.Ordinal).ToList()) {
                _resumeCandidates.TryRemove(agentId, out var candidate);

                var inFlight = _resumeAttempts.TryGetValue(agentId, out var attempt);

                if (inFlight) {
                    attempt!.Withdrawn = true;
                    withdrawn.Add(attempt);
                }

                // A resumed agent already live under this id deletes its own entry in its teardown.
                if (_agents.ContainsKey(agentId)) continue;

                if ((TryReadLedger(agentId) ?? candidate) is { } entry) ended.Add((entry, inFlight));
                DeleteLedger(agentId);
            }

            // A resume the host stop already cancelled left neither candidate nor attempt behind, only its
            // entry, which nothing live would delete and the next start would resume.
            foreach (var entry in LedgerEntriesForEndAgents()) {
                if (entry.State == ResumeState.Interrupted || _agents.ContainsKey(entry.AgentId)) continue;

                ended.Add((entry, false));
                DeleteLedger(entry.AgentId);
            }

            // A tombstone stays: it holds a worktree until its process is proven gone.
            foreach (var entry in ParticipantEntriesForEndAgents()) {
                if (IsTombstone(entry) || _agents.ContainsKey(entry.AgentId)) continue;

                _participantEntries[entry.AgentId] = 0;
                ended.Add((entry, false));
                DeleteLedger(entry.AgentId);
            }
        }

        foreach (var attempt in withdrawn) attempt.Cancel();

        // An attempt in flight may still have a runtime using its attachments and vendor state; the next boot's sweep
        // removes them once nothing ledgered owns them.
        foreach (var (entry, inFlight) in ended) {
            if (inFlight) continue;

            ReleaseResumeState(entry.Vendor, entry.AgentId);

            try {
                _attachmentStore.Remove(entry.AgentId);
            } catch (Exception ex) {
                LogCleanupStepFailed(ex, "removing a withdrawn resume's attachments", entry.AgentId);
            }
        }
    }

    IReadOnlyList<ResumeLedgerEntry> ParticipantEntriesForEndAgents() {
        try {
            return ParticipantLedger?.ReadAll() ?? [];
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            LogResumeLedgerFailed(ex, "reading", "*");
            return [];
        }
    }

    IReadOnlyList<ResumeLedgerEntry> LedgerEntriesForEndAgents() {
        try {
            return ResumeLedger?.ReadAll() ?? [];
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            LogResumeLedgerFailed(ex, "reading", "*");
            return [];
        }
    }

    async Task PrepareForShutdownResumeAsync(AgentInstance agent) {
        try {
            await PrepareForResumeAsync(agent, CancellationToken.None);
        } catch (Exception ex) {
            LogCleanupStepFailed(ex, "stopping for resume", agent.Id);
        }

        await TerminateForShutdownAsync(agent);
    }

    async Task ParkForShutdownAsync(AgentInstance reviewer, CancellationToken ct) {
        await ParkReviewerAsync(
            new ReapCandidate(reviewer, ReviewerParkedResumableReason, reviewer.ActivityClock.ActivitySeq, FencedOnActivity: false) { Park = true },
            ct);

        await TerminateForShutdownAsync(reviewer);
    }

    /// Idempotent: an agent a stop above already ended has nothing left to terminate.
    static async Task TerminateForShutdownAsync(AgentInstance agent) {
        try {
            await agent.ReadCts.CancelAsync();
            if (!agent.Runtime.HasExited) await agent.Runtime.TerminateAsync(TimeSpan.FromSeconds(5));
        } catch {
            /* best-effort */
        }
    }

    /// How long a daemon write waits for a session end holding the entry's lock.
    static readonly TimeSpan EntryLockWait = TimeSpan.FromSeconds(1);

    /// <summary>Marks the agent's entry for its successor: <see cref="ResumeState.Resuming"/>, or <see cref="ResumeState.Interrupted"/>
    /// when its session end is committed and only an operator may resume it. True when either kept the entry, which the
    /// stop then completes with the ring and a graceful exit; false when the agent is left to the ordinary shutdown.</summary>
    bool TryMarkResuming(AgentInstance agent) {
        if (StoreFor(agent.Id) is not { } ledger || !IsLedgered(agent)) {
            RecordUnkept(agent, KeepStopReport.LedgerUnavailable);
            return false;
        }

        lock (_ledgerLock) {
            // A kept agent's entry is gone; the server relaunches it.
            if (agent.PendingEndReason == StoppedKeepingSessionReason) return false;
            if (agent.IsCleanupStarted) {
                RecordUnkept(agent, KeepStopReport.AlreadyStopping);
                return false;
            }

            var now         = _time.GetUtcNow();
            var clock       = agent.ActivityClock.Snapshot();
            var interrupted = false;
            LockedUpdate result;

            try {
                // Another process can remove a live agent's entry; everything it held is still in memory.
                if (IsInteractive(agent) && _entriesWritten.ContainsKey(agent.Id) && !File.Exists(ledger.EntryPath(agent.Id))) {
                    ledger.Write(BuildLedgerEntry(agent, cmd: null, agent.IsPrivate ? "local" : "server", consent: null));
                    LogLedgerRecordedAgain(agent.Id);
                }

                result = ledger.TryUpdateUnderLock(agent.Id, entry => {
                    var vendorSession = agent.VendorSession ?? entry.VendorSession;

                    // A participant has no kcap continue to fall back on, so one with no session to reopen ends here.
                    if (entry.Participant is not null && (vendorSession is null || EndCommittedForCurrentSession(entry, agent))) return null;

                    // A soft end the session outlived is no end, though the write that would have cleared it may still be
                    // queued behind this one.
                    var outlived = OutlivedSoftEnd(entry, agent, agent.ActivityClock.LastTurnStartedUtcTicks);

                    // The end may be on its way to the server, so a successor must not resume this run on its own.
                    // An operator still can: the entry stays, interrupted, with everything a resume needs.
                    if (!outlived && EndCommittedForCurrentSession(entry, agent)) {
                        interrupted = true;

                        return entry with {
                            State         = ResumeState.Interrupted,
                            LastError     = EndCommittedInterruption,
                            UpdatedAt     = now,
                            AwaitingInput = agent.ActivityClock.NothingInFlight,
                            SessionId     = agent.SessionId ?? entry.SessionId,
                            VendorSession = vendorSession,
                            Launch        = WithShownTitle(entry.Launch, agent),
                        };
                    }

                    return entry with {
                        State                 = ResumeState.Resuming,
                        // A turn cut by an earlier stop is still owed until its marker is accepted; once it is, the entry
                        // may still name it on disk, and carrying it forward would mark the turn twice.
                        CutTurnId             = agent.Runtime.InFlightTurnId ?? (agent.CutTurnRecorded ? null : entry.CutTurnId),
                        PredecessorInstanceId = _config.InstanceId,
                        ResumingAt            = now,
                        UpdatedAt             = now,
                        AwaitingInput         = agent.ActivityClock.NothingInFlight,
                        SessionId             = agent.SessionId ?? entry.SessionId,
                        VendorSession         = vendorSession,
                        Participant           = entry.Participant is { } p ? p with { ActivitySeq = clock.ActivitySeq, AgeMs = clock.AgeMs } : null,
                        Launch                = WithShownTitle(entry.Launch, agent),
                        EndCommittedAt        = outlived ? null : entry.EndCommittedAt,
                        EndCommittedEpoch     = outlived ? null : entry.EndCommittedEpoch,
                        EndCommittedSession   = outlived ? null : entry.EndCommittedSession,
                        EndCommittedSoft      = outlived ? null : entry.EndCommittedSoft,
                    };
                }, EntryLockWait);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                LogResumeLedgerFailed(ex, "writing", agent.Id);
                RecordUnkept(agent, KeepStopReport.LedgerUnavailable);
                return false;
            }

            if (result != LockedUpdate.Written) {
                LogNotMarkedResuming(agent.Id, result.ToString());
                RecordUnkept(agent, result switch {
                    LockedUpdate.LockTimeout => KeepStopReport.LedgerLocked,
                    LockedUpdate.Unchanged   => KeepStopReport.NoSessionToReopen,
                    _                        => KeepStopReport.LedgerUnavailable,
                });
                return false;
            }

            // Exclusive: a pending resume skips the shutdown's ended report and keeps the recorder's claim for a successor
            // that will not take an interrupted entry.
            agent.ResumePending   = !interrupted;
            agent.KeptInterrupted = interrupted;

            if (interrupted) {
                LogKeptInterrupted(agent.Id);
                RecordUnkept(agent, KeepStopReport.SessionEnded);
            }

            return true;
        }
    }

    /// <summary>Records on the agent's entry whether it has anything in flight, so a successor of a daemon that was
    /// killed rather than stopped resumes an idle agent without a turn. Written off the edge's thread, which can be
    /// the PTY read loop: a ledger write waits on the entry lock, and that loop must never wait.</summary>
    void PersistWaitingSoon(AgentActivityClock clock) {
        if (ResumeLedger is null) return;
        if (_agents.Values.FirstOrDefault(a => ReferenceEquals(a.ActivityClock, clock)) is not { } agent || !IsInteractive(agent)) return;

        if (Interlocked.Increment(ref agent.UnpersistedWaitEdges) == 1) _ = Task.Run(() => PersistWaiting(agent));
    }

    /// <summary>Each pass writes the clock's value at that moment, so the edges counted before it are covered by it.
    /// Never throws.</summary>
    internal void PersistWaiting(AgentInstance agent) {
        var seen = Volatile.Read(ref agent.UnpersistedWaitEdges);

        do {
            try {
                lock (_ledgerLock) {
                    if (agent.IsCleanupStarted) return;

                    var waiting     = agent.ActivityClock.NothingInFlight;
                    var turnStarted = agent.ActivityClock.LastTurnStartedUtcTicks;
                    var reopened    = false;
                    var result      = ResumeLedger!.TryUpdateUnderLock(agent.Id, entry => {
                        // A stop has marked the entry for its successor; what the agent does while it ends must not undo that.
                        if (entry.State != ResumeState.Running) return null;

                        // A turn after a soft end means the session ran on: the watcher's idle timeout ended it while the
                        // process lived, and the server reopened it on the turn's lines. Left in place, the stale end would
                        // keep the next restart from resuming the agent. A real end is never cleared, nor a soft one the
                        // turn did not follow.
                        reopened = OutlivedSoftEnd(entry, agent, turnStarted);

                        return entry.AwaitingInput == waiting && !reopened ? null
                            : entry with {
                                AwaitingInput       = waiting,
                                UpdatedAt           = _time.GetUtcNow(),
                                Launch              = WithShownTitle(entry.Launch, agent),
                                EndCommittedAt      = reopened ? null : entry.EndCommittedAt,
                                EndCommittedEpoch   = reopened ? null : entry.EndCommittedEpoch,
                                EndCommittedSession = reopened ? null : entry.EndCommittedSession,
                                EndCommittedSoft    = reopened ? null : entry.EndCommittedSoft,
                            };
                    }, EntryLockWait);

                    if (result == LockedUpdate.LockTimeout) LogResumeLedgerFailed(new IOException("the entry stayed locked"), "writing", agent.Id);
                    else if (result == LockedUpdate.Written && reopened) LogEndCommitCleared(agent.Id);
                }
            } catch (Exception ex) {
                LogResumeLedgerFailed(ex, "writing", agent.Id);
            }
        } while ((seen = Interlocked.Add(ref agent.UnpersistedWaitEdges, -seen)) > 0);
    }

    /// <summary>The entry names the turn a keep stop cut until the server has accepted the resumed session's first event,
    /// the marker for it: a stop or crash before then would otherwise lose the marker and the record of the cut.</summary>
    async Task ForgetCutTurnOnceRecordedAsync(AgentInstance agent, AcpTranscriptForwarder forwarder, CancellationToken ct) {
        try {
            if (!await forwarder.FirstEventAccepted.WaitAsync(ct)) return;

            lock (_ledgerLock) {
                if (agent.IsCleanupStarted || StoreFor(agent.Id) is not { } ledger) return;

                agent.CutTurnRecorded = true;
                var result = ledger.TryUpdateUnderLock(agent.Id, entry => entry.CutTurnId is null ? null : entry with { CutTurnId = null }, EntryLockWait);
                if (result == LockedUpdate.LockTimeout) LogResumeLedgerFailed(new IOException("the entry stayed locked"), "writing", agent.Id);
            }
        } catch (OperationCanceledException) {
        } catch (Exception ex) {
            LogResumeLedgerFailed(ex, "writing", agent.Id);
        }
    }

    /// <summary>The successor registers and shows the entry's title until it reads the server's: a launch-time
    /// title, a cut of the goal, would stand over the title the session has been given since.</summary>
    static ResumeLaunchDescriptor WithShownTitle(ResumeLaunchDescriptor launch, AgentInstance agent) =>
        agent.ResolvedTitle is { Length: > 0 } shown ? launch with { Title = shown } : launch;

    /// <summary>An end committed for the session the agent now runs. One committed for an earlier session
    /// of the same process — a Claude <c>/clear</c> ends one session and starts the next — does not count;
    /// an unknown session on either side does.</summary>
    static bool EndCommittedForCurrentSession(ResumeLedgerEntry entry, AgentInstance agent) {
        if (entry.EndCommittedAt is null) return false;

        var ended   = WorkContextIds.CanonicalSessionId(entry.EndCommittedSession);
        var current = WorkContextIds.CanonicalSessionId(agent.SessionId ?? entry.SessionId);

        return ended is null || current is null || string.Equals(ended, current, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A soft end committed for the agent's current session that a turn started after.</summary>
    static bool OutlivedSoftEnd(ResumeLedgerEntry entry, AgentInstance agent, long turnStartedAtTicks) =>
        entry is { EndCommittedSoft: true, EndCommittedAt: { } committed }
     && turnStartedAtTicks > committed.UtcTicks
     && EndCommittedForCurrentSession(entry, agent);

    /// Written through a temp file created owner-only, so the ring is never readable by anyone else.
    void TryWriteRing(string agentId, byte[] ring) {
        var path = StoreFor(agentId)!.RingPath(agentId);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];

        try {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerOnlyFile;

            using (var stream = new FileStream(temp, options)) stream.Write(ring);

            File.Move(temp, path, overwrite: true);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            try { File.Delete(temp); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { /* best-effort */ }
            LogResumeRingFailed(ex, agentId);
        }
    }

    /// <param name="permissionMode">A local launch's mode, which has no <paramref name="cmd"/> to carry it.</param>
    internal ResumeLedgerEntry BuildLedgerEntry(
            AgentInstance agent, LaunchAgentCommand? cmd, string origin, LaunchConsentOutcome? consent, string? permissionMode = null) {
        var prior = TryReadLedger(agent.Id);
        var launch = new ResumeLaunchDescriptor(
            Prompt:           agent.Prompt,
            Model:            agent.Model,
            Effort:           agent.Effort,
            RepoPath:         agent.RepoPath,
            WorktreePath:     agent.Worktree.Path,
            Work:             agent.Work,
            GitRelativeCwd:   agent.Worktree.GitRelativeCwd,
            SandboxPolicy:    agent.SandboxPolicy,
            ApprovalPolicy:   agent.ApprovalPolicy,
            PermissionPreset: agent.PermissionPreset,
            McpConfigPath:    agent.McpConfigPath,
            Title:            agent.ResolvedTitle ?? agent.Title,
            TitleDerived:     agent.StartTitle?.Derived ?? true,
            IsPrivate:        agent.IsPrivate,
            Origin:           origin,
            RequesterUserId:  agent.RequesterUserId ?? cmd?.RequesterUserId,
            RequesterDisplay: agent.RequesterDisplay ?? cmd?.RequesterDisplay,
            ConsentSource:    consent?.Source,
            // The decision's own time: a rewrite keeps the stamp the pre-start entry took.
            ConsentAt:        consent is null ? null : prior?.Launch.ConsentAt ?? _time.GetUtcNow().ToString("O"),
            FlowRunId:        agent.FlowRunId,
            FlowRole:         agent.FlowRole,
            WorktreeBranch:       agent.Worktree.Branch,
            WorktreeIsStandalone: agent.Worktree.IsStandalone,
            WorktreeSourceRepo:   agent.Worktree.SourceRepo,
            PermissionMode:         cmd?.PermissionMode ?? permissionMode ?? prior?.Launch.PermissionMode,
            InactivityBoundSeconds: agent.InactivityBoundSeconds,
            AccountDirectory:       agent.Account?.Directory,
            AccountId:              agent.Account?.AccountId,
            ScratchWorkspace:       cmd is { ScratchWorkspace: true } ? true : prior?.Launch.ScratchWorkspace,
            WorktreeOwnsBranch:     agent.Worktree.OwnsBranch,
            ApprovalsReviewer:      agent.ApprovalsReviewer,
            AccountLabel:           agent.Account?.Label,
            HandoffSource:          agent.HandoffSource,
            ContextTools:           cmd?.ContextTools ?? prior?.Launch.ContextTools ?? agent.ContextServer?.Tools,
            Posture:                agent.Posture.Current);

        return NewRunningEntry(agent.Id, agent.Vendor, agent.ResumeTransport, agent.SessionId, agent.VendorSession, launch, prior) with {
            HasTerminal = agent.Runtime.EmitsTerminalOutput, TranscriptFormat = TranscriptFormatOf(agent),
            TranscriptPath = agent.TranscriptPath,
            KcapSessionId = agent.KcapSessionId,
            AwaitingInput = agent.ActivityClock.NothingInFlight,
            StartedAt = StartedAtOf(agent),
            Participant = IsInteractive(agent) ? null : ParticipantOf(agent, cmd, prior?.Participant),
        };
    }

    /// <summary>A launch that names no posture runs at write.</summary>
    static string PostureOf(LaunchAgentCommand cmd) => cmd.Posture ?? AgentPostures.Write;

    /// <summary>A live posture change, kept where a restart or a continuation resumes from.</summary>
    void RecordPosture(AgentInstance agent) {
        if (ResumeLedger is null) return;

        lock (_ledgerLock) {
            if (agent.IsCleanupStarted || TryReadLedger(agent.Id) is not { } entry || entry.Launch.Posture == agent.Posture.Current) return;

            TryWriteLedger(agent.Id, () => entry with { Launch = entry.Launch with { Posture = agent.Posture.Current }, UpdatedAt = _time.GetUtcNow() });
        }
    }

    /// <summary>The launch command is only at hand on the first write; a rewrite keeps what that one recorded.</summary>
    static ParticipantResume ParticipantOf(AgentInstance agent, LaunchAgentCommand? cmd, ParticipantResume? prior) =>
        new(agent.Kind,
            cmd?.McpAllowlist ?? prior?.McpAllowlist,
            cmd?.Tools ?? prior?.Tools,
            cmd?.ReviewerCertification is { } certification
                ? certification with { ExpectedDaemonConnectionId = "", ExpectedCliVersion = "" }
                : prior?.Certification,
            prior?.ActivitySeq ?? 0,
            prior?.AgeMs ?? 0,
            prior?.LastRoundInput,
            prior?.LastRoundAt);

    /// <summary>The round a participant was last sent, which only it carries the token of: a resume
    /// repeats it.</summary>
    void RecordRoundInput(AgentInstance agent, string input) {
        if (!_participantEntries.ContainsKey(agent.Id)) return;

        lock (_ledgerLock) {
            if (agent.IsCleanupStarted || TryReadLedger(agent.Id) is not { Participant: { } participant } entry) return;

            TryWriteLedger(agent.Id, () => entry with {
                Participant = participant with { LastRoundInput = input, LastRoundAt = _time.GetUtcNow() }, UpdatedAt = _time.GetUtcNow()
            });
        }
    }

    /// The entry an admitted server launch records before its runtime starts, from the command and
    /// the resolved worktree; no <see cref="AgentInstance"/> exists yet.
    ResumeLedgerEntry BuildPreStartLedgerEntry(
            LaunchAgentCommand cmd, string? prompt, string? model, string? effort, WorktreeInfo worktree,
            WorkLocation work, LaunchConsentOutcome consent, string? pinnedSessionId, string? kcapSessionId, ResolvedAccount? account) {
        var launch = new ResumeLaunchDescriptor(
            Prompt:           prompt,
            Model:            model,
            Effort:           effort,
            RepoPath:         cmd.RepoPath,
            WorktreePath:     worktree.Path,
            Work:             work,
            GitRelativeCwd:   worktree.GitRelativeCwd,
            SandboxPolicy:    cmd.CodexPosture?.Sandbox,
            ApprovalPolicy:   cmd.CodexPosture?.Approval,
            PermissionPreset: cmd.AcpPermissionPreset,
            McpConfigPath:    null,
            Title:            StartTitleOf(cmd)?.Text ?? AgentStartTitle.Shorten(prompt),
            TitleDerived:     StartTitleOf(cmd)?.Derived ?? true,
            IsPrivate:        false,
            Origin:           "server",
            RequesterUserId:  cmd.RequesterUserId,
            RequesterDisplay: cmd.RequesterDisplay,
            ConsentSource:    consent.Source,
            ConsentAt:        _time.GetUtcNow().ToString("O"),
            FlowRunId:        cmd.FlowRunId,
            FlowRole:         cmd.FlowRole,
            WorktreeBranch:       worktree.Branch,
            WorktreeIsStandalone: worktree.IsStandalone,
            WorktreeSourceRepo:   worktree.SourceRepo,
            PermissionMode:         cmd.PermissionMode,
            InactivityBoundSeconds: cmd.InactivityBoundSeconds,
            AccountDirectory:       account?.Directory,
            AccountId:              account?.AccountId,
            ScratchWorkspace:       cmd.ScratchWorkspace ? true : null,
            WorktreeOwnsBranch:     worktree.OwnsBranch,
            ApprovalsReviewer:      cmd.CodexPosture?.ApprovalsReviewer,
            AccountLabel:           account?.Label,
            HandoffSource:          cmd.Handoff?.Source,
            ContextTools:           cmd.ContextTools,
            Posture:                PostureOf(cmd));

        return NewRunningEntry(cmd.AgentId, cmd.Vendor, PreStartTransport, null, pinnedSessionId ?? cmd.ResumeSessionId, launch, prior: null)
            with { KcapSessionId = kcapSessionId };
    }

    ResumeLedgerEntry NewRunningEntry(
            string agentId, string vendor, string transport, string? sessionId, string? vendorSession,
            ResumeLaunchDescriptor launch, ResumeLedgerEntry? prior) {
        var now = _time.GetUtcNow();

        return new ResumeLedgerEntry(
            SchemaVersion:         ResumeLedgerEntry.CurrentSchemaVersion,
            AgentId:               agentId,
            DaemonId:              _daemonId,
            CreatedAt:             prior?.CreatedAt ?? now,
            UpdatedAt:             now,
            Vendor:                vendor,
            Transport:             transport,
            SessionId:             sessionId,
            VendorSession:         vendorSession,
            Launch:                launch,
            State:                 ResumeState.Running,
            Attempts:              0,
            LastError:             null,
            PredecessorInstanceId: null,
            ResumingAt:            null,
            DaemonInstanceId:      _config.InstanceId,
            RunEpoch:              _daemonEpoch,
            LaunchEpoch:           prior?.LaunchEpoch ?? _daemonEpoch);
    }

    /// A Claude session is named by the daemon so the ledger holds it before the transcript exists;
    /// only a launch that gets a ledger entry is pinned.
    static string? MintPinnedSessionId(LaunchAgentCommand cmd) =>
        cmd.Kind == LaunchKind.Default && string.Equals(cmd.Vendor, "claude", StringComparison.OrdinalIgnoreCase)
            ? Guid.NewGuid().ToString()
            : null;

    internal void WriteLedger(
            AgentInstance agent, LaunchAgentCommand? cmd, string origin, LaunchConsentOutcome? consent, string? permissionMode = null) {
        if (ResumeLedger is null || !IsLedgered(agent)) return;

        lock (_ledgerLock) {
            if (agent.IsCleanupStarted) return;
            if (!IsInteractive(agent)) _participantEntries[agent.Id] = 0;
            TryWriteLedger(agent.Id, () => BuildLedgerEntry(agent, cmd, origin, consent, permissionMode));
        }
    }

    void WritePreStartLedger(
            LaunchAgentCommand cmd, string? prompt, string? model, string? effort, WorktreeInfo worktree,
            WorkLocation work, LaunchConsentOutcome consent, string? pinnedSessionId, string? kcapSessionId, ResolvedAccount? account) {
        if (ResumeLedger is null || cmd.Kind != LaunchKind.Default) return;

        lock (_ledgerLock) {
            // A live agent under this id owns the entry; a colliding launch must not overwrite it.
            if (_agents.ContainsKey(cmd.AgentId)) return;
            TryWriteLedger(cmd.AgentId, () => BuildPreStartLedgerEntry(cmd, prompt, model, effort, worktree, work, consent, pinnedSessionId, kcapSessionId, account));
        }
    }

    internal void UpdateLedgerSession(AgentInstance agent) {
        if (ResumeLedger is null || !IsLedgered(agent)) return;

        lock (_ledgerLock) {
            if (agent.IsCleanupStarted || TryReadLedger(agent.Id) is not { } entry) return;

            TryWriteLedger(agent.Id, () => entry with {
                SessionId = agent.SessionId, VendorSession = agent.VendorSession, TranscriptPath = agent.TranscriptPath,
                KcapSessionId = agent.KcapSessionId, UpdatedAt = _time.GetUtcNow()
            });
        }
    }

    /// Removes the entry of a launch that never published an agent. An id a live agent still holds
    /// is that agent's entry, not this launch's.
    void DiscardFailedLaunchLedger(string agentId) {
        if (ResumeLedger is null || _agents.ContainsKey(agentId)) return;

        DeleteLedger(agentId);
    }

    void DeleteLedger(string agentId) {
        if (StoreFor(agentId) is not { } ledger) return;

        lock (_ledgerLock) {
            try {
                ledger.Delete(agentId);
                _participantEntries.TryRemove(agentId, out _);
                _entriesWritten.TryRemove(agentId, out _);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                LogResumeLedgerFailed(ex, "deleting", agentId);
                return;
            }
        }

        ForgetHolder(agentId);
    }

    /// <summary>An agent neither live nor ledgered holds no shared workspace, or a host adopted from its entry would
    /// keep a released workspace's tree forever. A live agent leaves at its own teardown.</summary>
    void ForgetHolder(string agentId) {
        if (!_agents.ContainsKey(agentId)) _ = LeaveQuietlyAsync(agentId);
    }

    async Task LeaveQuietlyAsync(string agentId) {
        try {
            await SharedWorkspaces.LeaveAsync(agentId);
        } catch (Exception ex) {
            LogCleanupStepFailed(ex, "leaving a shared workspace", agentId);
        }
    }

    /// <summary>Under the entry lock, carrying over an end a session committed meanwhile, unless
    /// <paramref name="newRun"/>: a resumed run starts with none.</summary>
    void TryWriteLedger(string agentId, Func<ResumeLedgerEntry> build, bool newRun = false) {
        try {
            var ledger = StoreFor(agentId)!;
            var result = ledger.TryUpdateUnderLock(agentId, current => newRun ? build() : build() with {
                EndCommittedAt      = current.EndCommittedAt,
                EndCommittedEpoch   = current.EndCommittedEpoch,
                EndCommittedSession = current.EndCommittedSession,
                EndCommittedSoft    = current.EndCommittedSoft,
            }, EntryLockWait);

            if (result == LockedUpdate.NoEntry) ledger.Write(build());
            else if (result == LockedUpdate.LockTimeout) LogResumeLedgerFailed(new IOException("the entry stayed locked"), "writing", agentId);

            if (result != LockedUpdate.LockTimeout) _entriesWritten[agentId] = 0;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            LogResumeLedgerFailed(ex, "writing", agentId);
        }
    }

    ResumeLedgerEntry? TryReadLedger(string agentId) {
        try {
            return StoreFor(agentId)?.TryRead(agentId);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            LogResumeLedgerFailed(ex, "reading", agentId);
            return null;
        }
    }

    /// <summary>What a resume launch carries past an ordinary admitted launch.</summary>
    internal sealed record ResumeLaunch(ResumeLedgerEntry Entry, WorktreeInfo Worktree) {
        /// <summary>The instance the launch built, once it exists.</summary>
        public AgentInstance? Agent { get; set; }

        /// <summary>A refused registration's process, still alive by its pid and start identity after the kill.</summary>
        public ProcessEvidence? Survivor { get; set; }

        /// <summary>The ledger entry whose resume this launch is: a withdrawal of it stops the launch.</summary>
        public string AttemptOf { get; init; } = Entry.AgentId;

        /// <summary>A continuation writes its entry only once it takes the worktree over.</summary>
        public bool DefersLedger { get; init; }

        /// <summary>Ends the runtime start with the attempt: a stop during the handshake must not wait for the vendor.</summary>
        public CancellationToken Token { get; init; }

        /// <summary>The registration waits out a server outage. Only the resume lane's launches do: a launch a server
        /// command started runs inside that command's handler.</summary>
        public bool WaitsForServer { get; init; }

        /// <summary>The agent was waiting when its predecessor stopped it and resumes with no turn: it is published
        /// waiting, before anything can deliver it input.</summary>
        public bool StartsWaiting { get; init; }

        /// <summary>Its vendor answers again a prompt the restart cut before it was answered.</summary>
        public bool RerunsCutTurn { get; init; }

        /// <summary>A failure keeps no worktree, ledger entry or PID record for a later resume.</summary>
        public bool KeepsNothing { get; init; }

        /// <summary>The held workspace the resumed session joins as a holder before it starts.</summary>
        public SharedWorkspaceLaunch? Joins { get; init; }

        /// <summary>The source's lease, which the published agent holds until a stop or its readiness verdict lets go.</summary>
        public SourceLeaseKeeper? Lease { get; init; }

        /// <summary>The server's reason, empty when it gave none, once it refused the registration.</summary>
        public string? RefusedRegistration { get; set; }

        /// <summary>Why the account the entry recorded can no longer be used, once the launch refused it.</summary>
        public string? AccountRefusal { get; set; }

        public WorkLocation Work      => Entry.Launch.Work;
        public bool         IsPrivate => Entry.Launch.IsPrivate;
        public string       Origin    => Entry.Launch.Origin;
    }

    const string NativeResumeUnsupported   = "native_resume_unsupported";
    const string StoppedDuringResume       = "stopped";
    const string TranscriptRefusedReason   = "acp_binding_unavailable";
    const string RegistrationRefusedReason = "registration_refused";

    /// <summary>The server's refusal of a registration whose own run it already saw end.</summary>
    const string RunEndedRefusal = "run_ended";

    static bool TranscriptRefused(AgentInstance agent) => agent.ReopenedTranscript == ReopenedTranscript.Refused;

    static readonly TimeSpan ReadinessPoll = TimeSpan.FromMilliseconds(50);

    /// How long an interrupted entry waits for `kcap agent resume` or `stop` before a start reaps it.
    static readonly TimeSpan InterruptedRetention = TimeSpan.FromDays(30);

    readonly ConcurrentDictionary<string, ResumeLedgerEntry> _resumeCandidates = new(StringComparer.Ordinal);

    /// <summary>Guarded by <see cref="_ledgerLock"/>.</summary>
    readonly Dictionary<string, ResumeAttempt> _resumeAttempts = new(StringComparer.Ordinal);
    readonly List<ResumeLedgerEntry> _resumeOrder = [];
    readonly List<(ResumeLedgerEntry Entry, string Reason)> _interruptedAtBoot = [];

    /// <summary>Entries boot interrupted because the reaper could not yet prove their predecessor's process gone;
    /// each resumes once it can.</summary>
    readonly ConcurrentDictionary<string, byte> _awaitingPredecessor = new(StringComparer.Ordinal);

    int _bootInterruptsReported;
    string[] _ledgerWorktrees = [];
    string[] _ledgerAgentIds  = [];
    string[] _ledgerOwnIds    = [];

    SemaphoreSlim? _resumeLane;

    SemaphoreSlim ResumeLane =>
        _resumeLane ?? Interlocked.CompareExchange(ref _resumeLane, new SemaphoreSlim(Math.Max(1, _config.ResumeConcurrency)), null) ?? _resumeLane!;

    /// <summary>The kcap continue fallback, tried when a native resume is unavailable or fails.</summary>
    internal Func<ResumeLedgerEntry, string, CancellationToken, Task<ResumeOutcome>> ContinueEntry {
        get => field ??= ContinueEntryAsync;
        set;
    }

    /// <summary>Sorts the predecessor's ledger into candidates and entries interrupted at boot. Runs
    /// after the orphan reaper, whose unresolved records it reads, and before the server connect that
    /// claims the candidates. False when the ledger could not be read: the keep-sets are then empty, and
    /// a sweep against them would delete what the ledger protects.</summary>
    internal bool LoadResumeLedger() {
        _startedAt = _time.GetTimestamp();

        if (ResumeLedger is not { } ledger) return true;

        IReadOnlyList<ResumeLedgerEntry> entries;

        try {
            entries = ledger.ReadAll();
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            LogResumeLedgerUnreadable(ex);
            return false;
        }

        SortResumeLedger(entries);

        return SortParticipants();
    }

    /// <summary>Planned participant stops of the boot just before this one go ahead of every interactive
    /// candidate; the rest are failed once the lane starts. False when the store could not be read, with
    /// the same meaning as for the interactive ledger.</summary>
    bool SortParticipants() {
        if (ParticipantLedger is not { } ledger) return true;

        IReadOnlyList<ResumeLedgerEntry> entries;

        try {
            entries = ledger.ReadAll();
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            LogResumeLedgerUnreadable(ex);
            return false;
        }

        var now   = _time.GetUtcNow();
        var queue = new List<ResumeLedgerEntry>();

        foreach (var entry in entries) {
            _participantEntries[entry.AgentId] = 0;

            if (IsTombstone(entry)) continue;

            if (ParticipantIneligibility(entry, _config.PriorInstanceId, now, _config.AutoResume) is { } reason) {
                _participantFailuresAtBoot.Add((entry, reason));
            } else {
                _resumeCandidates[entry.AgentId] = entry;
                queue.Add(entry);
            }
        }

        _resumeOrder.InsertRange(0, queue);
        _ledgerWorktrees = [.. _ledgerWorktrees, .. entries.Where(KeepsItsDirectory).Select(e => e.Launch.WorktreePath)];
        _ledgerAgentIds  = [.. _ledgerAgentIds.Concat(entries.Select(e => e.AgentId)).Distinct(StringComparer.Ordinal)];
        _ledgerOwnIds    = [.. _ledgerOwnIds.Concat(entries.Select(e => e.AgentId)).Distinct(StringComparer.Ordinal)];

        return true;
    }

    /// <summary>How long a participant's planned stop stays resumable: the server keeps its claim this long.</summary>
    static readonly TimeSpan ParticipantClaimLifetime = TimeSpan.FromMinutes(15);

    const string TombstonePrefix = "tombstone:";

    /// <summary>Why a keep-agents shutdown left a live agent interrupted rather than resuming.</summary>
    internal const string EndCommittedInterruption = "session_end_committed";

    static bool IsTombstone(ResumeLedgerEntry entry) =>
        entry.State == ResumeState.Interrupted && entry.LastError?.StartsWith(TombstonePrefix, StringComparison.Ordinal) == true;

    /// <summary>Whether boot will resume this participant under its own id. Read before the ledger is sorted.</summary>
    bool ParticipantResumes(string agentId) {
        try {
            return ParticipantLedger?.TryRead(agentId) is { } entry
                && ParticipantIneligibility(entry, _config.PriorInstanceId, _time.GetUtcNow(), _config.AutoResume) is null;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            LogResumeLedgerFailed(ex, "reading", agentId);
            return false;
        }
    }

    /// <summary>Why a participant entry must not be resumed, or null when it may.</summary>
    internal static string? ParticipantIneligibility(ResumeLedgerEntry entry, string? priorInstanceId, DateTimeOffset now, bool autoResume) =>
        !autoResume                                                                       ? "auto_resume_off"
      : entry.State != ResumeState.Resuming || entry.ResumingAt is null                   ? "not_planned"
      : now - entry.ResumingAt.Value > ParticipantClaimLifetime                           ? "stale"
      : priorInstanceId is null || !string.Equals(entry.PredecessorInstanceId, priorInstanceId, StringComparison.Ordinal) ? "not_predecessor"
      : !Directory.Exists(entry.Launch.WorktreePath)                                      ? "worktree_missing"
      : entry.VendorSession is null                                                       ? "session_missing"
      :                                                                                     null;

    readonly List<(ResumeLedgerEntry Entry, string Reason)> _participantFailuresAtBoot = [];

    /// <summary>Guarded by <see cref="_ledgerLock"/>.</summary>
    readonly Dictionary<string, HeldParticipantInput> _heldInput = new(StringComparer.Ordinal);
    readonly DispatchedInputLedger _dispatchedInputs;

    /// <summary>How long after start the server is kept from proving old participants absent while this
    /// daemon resumes its own; every participant still unpublished then is failed.</summary>
    internal TimeSpan ParticipantRecoveryDeadline { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>When the ledger was loaded, which is daemon start for the deadline's purposes.</summary>
    long _startedAt;

    bool ParticipantRecoveryDeadlinePassed => _time.GetElapsedTime(_startedAt) >= ParticipantRecoveryDeadline;

    /// <summary>A participant candidate not yet published: the server's absence proof ignores resume
    /// claims, so it would record that participant dead.</summary>
    bool ParticipantRecoveryPending() =>
        !ParticipantRecoveryDeadlinePassed
     && _resumeCandidates.Values.Any(e => e.Participant is not null && !_agents.ContainsKey(e.AgentId));

    IReadOnlyList<string> PendingParticipantIds() =>
        [.. _resumeCandidates.Values.Where(e => e.Participant is not null).Select(e => e.AgentId)];

    /// <summary>Withdraws a participant still resuming, as a stop of it does. True once it can no longer
    /// publish.</summary>
    async Task<bool> WithdrawPendingAsync(string agentId) {
        var discard = DiscardResumeEntry(agentId);

        if (discard.Live is { } late) return await StopAgentCoreAsync(late);
        if (discard is { LeavesResourcesToStop: true, Entry: { } entry }) await RemoveDiscardedResourcesAsync(entry);

        return discard.Discarded;
    }

    async Task ObserveDeadlineAsync(CancellationToken ct) {
        try {
            await EnforceParticipantDeadlineAsync(ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        } catch (Exception ex) {
            LogResumeLaneFailed(ex);
        }
    }

    async Task EnforceParticipantDeadlineAsync(CancellationToken ct) {
        var left = ParticipantRecoveryDeadline - _time.GetElapsedTime(_startedAt);
        if (left > TimeSpan.Zero) await Task.Delay(left, _time, ct);

        foreach (var entry in _resumeCandidates.Values.Where(e => e.Participant is not null).ToList()) {
            var discard = DiscardResumeEntry(entry.AgentId);

            // Published, but its registration or readiness has not settled: a candidate is removed once it does.
            if (discard.Live is { } late) {
                WithdrawAttempt(entry.AgentId);
                await DropHeldInputAsync(entry.AgentId);
                await StopAgentCoreAsync(late);
                // After the stop, whose Completed status would clear the failure on the server.
                if (!entry.Launch.IsPrivate) await ReportResumeFailedAsync(entry, "recovery_deadline", null, ct);
                continue;
            }

            if (!discard.Discarded) continue;

            if (!entry.Launch.IsPrivate) await ReportResumeFailedAsync(entry, "recovery_deadline", null, ct);
            if (discard.LeavesResourcesToStop) await RemoveDiscardedResourcesAsync(entry);
        }

        _statusNotifier.Pulse();
    }

    void WithdrawAttempt(string agentId) {
        ResumeAttempt? attempt;

        lock (_ledgerLock) {
            if (!_resumeAttempts.TryGetValue(agentId, out attempt)) return;
            attempt.Withdrawn = true;
        }

        attempt.Cancel();
    }

    /// <summary>True when the input was held for a participant still resuming, false when its queue is
    /// full, null when it is not for one: it is delivered, or dropped, as any other input. Once a queue
    /// exists every later input joins it, so release keeps arrival order.</summary>
    bool? TryHoldForResume(SendInputCommand cmd) {
        lock (_ledgerLock) {
            if (!_heldInput.TryGetValue(cmd.AgentId, out var held)) {
                if (_agents.ContainsKey(cmd.AgentId)
                 || !_resumeCandidates.TryGetValue(cmd.AgentId, out var entry) || entry.Participant is null) return null;

                _heldInput[cmd.AgentId] = held = new HeldParticipantInput();
            }

            return held.TryHold(cmd);
        }
    }

    /// <summary>Delivers what was held for a participant that has resumed, oldest first.</summary>
    async Task ReleaseHeldInputAsync(string agentId) {
        while (true) {
            SendInputCommand next;

            lock (_ledgerLock) {
                if (!_heldInput.TryGetValue(agentId, out var held)) return;

                if (!held.TryTake(out next)) {
                    _heldInput.Remove(agentId);
                    return;
                }
            }

            try {
                await DeliverSendInputAsync(next);
            } catch (Exception ex) {
                // Forgotten so the server's resend can deliver it; the rest of the queue still goes.
                if (next.DispatchId is { } failed) _dispatchedInputs.Forget(failed);
                LogHeldInputDeliveryFailed(ex, agentId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Delivering a held round to agent {AgentId} failed; the server resends it")]
    partial void LogHeldInputDeliveryFailed(Exception ex, string agentId);

    /// <summary>A participant whose resume ended unpublished is gone, which is what each held input is told.</summary>
    async Task DropHeldInputAsync(string agentId) {
        List<SendInputCommand> dropped = [];

        lock (_ledgerLock) {
            if (!_heldInput.Remove(agentId, out var held)) return;

            while (held.TryTake(out var cmd)) dropped.Add(cmd);
        }

        foreach (var cmd in dropped) await ReportInputDroppedAsync(cmd, SendInputDropReason.UnknownAgent);
    }

    /// <summary>The one end of a participant that will not be resumed: reported failed so the server
    /// records its death and the flow heals, then removed — or, while a process of it may still be running,
    /// kept as a tombstone that holds its worktree until the reaper resolves it.</summary>
    async Task FailParticipantAsync(ResumeLedgerEntry entry, string reason, int? exitCode, CancellationToken ct) {
        LogParticipantNotResumed(entry.AgentId, LastErrorOf(reason, exitCode));
        await DropHeldInputAsync(entry.AgentId);

        if (!entry.Launch.IsPrivate) await ReportResumeFailedAsync(entry, reason, exitCode, ct);

        if (IsUnresolved(entry.AgentId)) {
            lock (_ledgerLock) {
                TryWriteLedger(entry.AgentId, () => entry with {
                    State = ResumeState.Interrupted, LastError = TombstonePrefix + reason, UpdatedAt = _time.GetUtcNow()
                });
            }

            return;
        }

        DeleteLedger(entry.AgentId);
        await RemoveDiscardedResourcesAsync(entry);
    }

    bool IsUnresolved(string agentId) =>
        _agents.ContainsKey(agentId) || _orphanReaper?.BlockedCandidates().Any(c => c.AgentId == agentId) == true;

    int _sweepingTombstones;

    /// <summary>Removes each tombstone whose last process is now proven gone. Single-flight; never throws.</summary>
    internal async Task SweepParticipantTombstonesAsync() {
        if (ParticipantLedger is not { } ledger || Interlocked.Exchange(ref _sweepingTombstones, 1) == 1) return;

        try {
            foreach (var entry in ledger.ReadAll().Where(IsTombstone)) {
                if (IsUnresolved(entry.AgentId)) continue;

                DeleteLedger(entry.AgentId);
                await RemoveDiscardedResourcesAsync(entry);
            }
        } catch (Exception ex) {
            LogCleanupStepFailed(ex, "sweeping participant tombstones", "*");
        } finally {
            Volatile.Write(ref _sweepingTombstones, 0);
        }
    }

    /// An entry from an older daemon has no transcript path; a Claude one is found by its session where its CLI
    /// writes it, so the chat of an agent that stays interrupted can still open. UpdatedAt is kept: it times retention.
    /// A newer-schema entry is left alone, as rewriting it would drop the fields this version does not know.
    ResumeLedgerEntry WithTranscriptPath(ResumeLedgerEntry entry) {
        if (entry is not { TranscriptPath: null, Vendor: "claude", TranscriptFormat: null or TranscriptFormats.Vendor }
         || entry.SchemaVersion > ResumeLedgerEntry.CurrentSchemaVersion
         || (entry.VendorSession ?? entry.SessionId) is not { } session)
            return entry;

        var paths = entry.Launch.AccountDirectory is { } directory
            ? AccountLayouts.Claude(_config.Home, directory)
            : _harnesses.Of<ClaudeHarness>().Paths;
        if (SessionTranscriptLocator.TryLocateSession(paths.ProjectDir(entry.Launch.WorktreePath), session) is not { } found)
            return entry;

        var filled = entry with { TranscriptPath = found.Path };
        lock (_ledgerLock) TryWriteLedger(entry.AgentId, () => filled);

        return filled;
    }

    void SortResumeLedger(IReadOnlyList<ResumeLedgerEntry> entries) {
        var blocked = (_orphanReaper?.BlockedCandidates() ?? []).Select(c => c.AgentId).ToHashSet(StringComparer.Ordinal);
        var beat    = _predecessorBeat = DaemonHeartbeat.LastBeat(_config.Store, _config.Name);
        var now     = _time.GetUtcNow();

        foreach (var stale in entries.Where(e => e.State == ResumeState.Interrupted && now - e.UpdatedAt > InterruptedRetention))
            DeleteLedger(stale.AgentId);

        entries = [.. entries.Where(e => e.State != ResumeState.Interrupted || now - e.UpdatedAt <= InterruptedRetention).Select(WithTranscriptPath)];

        _ledgerWorktrees = [.. entries.Where(KeepsItsDirectory).Select(e => e.Launch.WorktreePath)];
        _ledgerAgentIds  = [.. entries.SelectMany(e => (e.InheritedAgentIds ?? []).Append(e.AgentId)).Distinct(StringComparer.Ordinal)];
        _ledgerOwnIds    = [.. entries.Select(e => e.AgentId).Distinct(StringComparer.Ordinal)];

        foreach (var entry in entries) {
            if (entry.State == ResumeState.Interrupted) continue;

            var reason = !_config.AutoResume                                 ? "auto_resume_off"
                       : _config.ResumeMaxAge > TimeSpan.Zero && now - LastAlive(entry, beat) > _config.ResumeMaxAge ? "too_old"
                       : blocked.Contains(entry.AgentId)                     ? PredecessorProcessUnresolved
                       : !Directory.Exists(entry.Launch.WorktreePath)        ? "worktree_missing"
                       :                                                       null;

            if (reason is null) {
                _resumeCandidates[entry.AgentId] = entry;
                _resumeOrder.Add(entry);
            } else {
                InterruptEntry(entry.AgentId, reason);
                _interruptedAtBoot.Add((entry, reason));
                if (reason == PredecessorProcessUnresolved && entry.Participant is null) _awaitingPredecessor[entry.AgentId] = 0;
            }
        }
    }

    /// <summary>The predecessor's last heartbeat, read once at boot before this daemon's own beat overwrites it. A
    /// killed daemon wrote its entries last at launch, so without it a nudge names the launch as the interruption.</summary>
    DateTimeOffset? _predecessorBeat;

    DateTimeOffset InterruptedAt(ResumeLedgerEntry entry) => LastAlive(entry, _predecessorBeat);

    /// <summary>The latest of the entry's write, its resuming stamp and the last heartbeat. A heartbeat file
    /// outlives the incarnation that wrote it, so it never hides a newer write.</summary>
    static DateTimeOffset LastAlive(ResumeLedgerEntry entry, DateTimeOffset? beat) {
        var alive = entry.UpdatedAt;
        if (entry.ResumingAt is { } resuming && resuming > alive) alive = resuming;
        if (beat is { } b && b > alive) alive = b;

        return alive;
    }

    /// <summary>The candidates still waiting on their resume, private agents excluded.</summary>
    internal ResumingAgentClaim[] ResumingClaims() => [
        .. _resumeCandidates.Values
            .Where(e => !e.Launch.IsPrivate)
            .Select(e => new ResumingAgentClaim(e.AgentId, e.PredecessorInstanceId ?? e.DaemonInstanceId ?? "", e.SessionId))
    ];

    /// <summary>Ledger entries with no live agent, as <c>kcap agent ls</c> shows them: the candidates the
    /// resume lane still holds, then the interrupted entries with their reason. <paramref name="includeLive"/>
    /// keeps the entries of agents live right now, for a caller reconciling against its own live observation.</summary>
    internal IReadOnlyList<(ResumeLedgerEntry Entry, string Status, string State)> LedgerOnlyAgents(bool includeLive = false) {
        // Under the lock a retry takes to write its entry and add its candidate, so no entry is caught
        // between the two and missing from both.
        lock (_ledgerLock) return LedgerOnlyAgentsLocked(includeLive);
    }

    IReadOnlyList<(ResumeLedgerEntry Entry, string Status, string State)> LedgerOnlyAgentsLocked(bool includeLive) {
        var rows = _resumeCandidates.Values
            .Where(e => includeLive || !_agents.ContainsKey(e.AgentId))
            .OrderBy(e => e.CreatedAt)
            .Select(e => (e, "Resuming", "resuming"))
            .ToList();

        IReadOnlyList<ResumeLedgerEntry> entries;

        try {
            entries = ResumeLedger?.ReadAll() ?? [];
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            LogResumeLedgerUnreadable(ex);
            return rows;
        }

        rows.AddRange(entries
            .Where(e => e.State == ResumeState.Interrupted && (includeLive || !_agents.ContainsKey(e.AgentId)) && !_resumeCandidates.ContainsKey(e.AgentId))
            .OrderBy(e => e.CreatedAt)
            .Select(e => (e, "Interrupted", e.LastError is { Length: > 0 } reason ? $"interrupted ({reason})" : "interrupted")));

        return rows;
    }

    /// <summary>What <see cref="DiscardResumeEntry"/> did. <see cref="Entry"/> is the discarded entry, null
    /// when nothing was; <see cref="Live"/> is the agent published under the id when that is why, so a
    /// caller that missed it a moment earlier can stop it as live.</summary>
    internal readonly record struct ResumeDiscard(ResumeLedgerEntry? Entry, bool AttemptInFlight, AgentInstance? Live) {
        public bool Discarded => Entry is not null;

        /// <summary>The stop releases the entry's worktree and attachments itself; an attempt in flight
        /// releases them once it has ended.</summary>
        public bool LeavesResourcesToStop => Entry is not null && !AttemptInFlight;
    }

    /// <summary>`kcap agent stop` of an agent the daemon is not running: deletes its entry and ring and
    /// withdraws it from the resume lane. False when there is a live agent or no entry.</summary>
    internal bool TryDiscardResumeEntry(string agentId) => DiscardResumeEntry(agentId).Discarded;

    internal ResumeDiscard DiscardResumeEntry(string agentId) {
        if (StoreFor(agentId) is not { } ledger) return default;

        ResumeAttempt?     attempt;
        ResumeLedgerEntry? entry;

        // Under the lock a resume publishes under: either the agent is live and its own stop applies,
        // or the attempt is withdrawn before it can publish.
        lock (_ledgerLock) {
            if (_agents.TryGetValue(agentId, out var live)) return new ResumeDiscard(null, false, live);
            if ((entry = TryReadLedger(agentId)) is null) return default;

            try {
                ledger.Delete(agentId);
                _participantEntries.TryRemove(agentId, out _);
                _entriesWritten.TryRemove(agentId, out _);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                LogResumeLedgerFailed(ex, "deleting", agentId);
                return default;
            }

            _resumeCandidates.TryRemove(agentId, out _);

            if (_resumeAttempts.TryGetValue(agentId, out attempt)) {
                attempt.Withdrawn = true;
                attempt.Discarded = true;
            }
        }

        attempt?.Cancel();
        _statusNotifier.Pulse();
        ForgetHolder(agentId);

        return new ResumeDiscard(entry, attempt is not null, null);
    }

    /// <summary>The owned worktree, attachment directory and vendor resume state of a discarded entry, as a normal
    /// stop removes them. A borrowed, external or held path is never touched. Never throws.</summary>
    async Task RemoveDiscardedResourcesAsync(ResumeLedgerEntry entry) {
        ReleaseResumeState(entry.Vendor, entry.AgentId);

        try {
            await SharedWorkspaces.LeaveAsync(entry.AgentId, () => RemoveUnlessHeldAsync(entry.Launch.Work, ResumedWorktree(entry), entry.AgentId));
        } catch (Exception ex) {
            LogCleanupStepFailed(ex, "removing a discarded resume's worktree", entry.AgentId);
        }

        try {
            _attachmentStore.Remove(entry.AgentId);
        } catch (Exception ex) {
            LogCleanupStepFailed(ex, "removing a discarded resume's attachments", entry.AgentId);
        }
    }

    /// <summary>What the agent's vendor kept outside its runtime for a resume, once the agent has really ended. Never
    /// throws.</summary>
    void ReleaseResumeState(string vendor, string agentId) {
        if (!_runtimeFactories.TryGetValue(vendor, out var factory)) return;

        try {
            factory.ReleaseResumeState(agentId);
        } catch (Exception ex) {
            LogCleanupStepFailed(ex, "releasing resume state", agentId);
        }
    }

    /// <summary>Discards each interrupted entry whose session <paramref name="agent"/> now runs in the same directory.
    /// Retrying one would run the session twice, and until it goes it holds any shared workspace it joined, so the
    /// group's release could never finish that tree. Never throws.</summary>
    async Task DiscardReplacedInterruptedAsync(AgentInstance agent, string? resumedSession) {
        if (ResumeLedger is not { } ledger || SessionId.Parse(SessionIds.Canonical(resumedSession)) is not { } session) return;

        IReadOnlyList<ResumeLedgerEntry> entries;
        try {
            entries = ledger.ReadAll();
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            LogResumeLedgerFailed(ex, "reading", "*");
            return;
        }

        bool Same(string? candidate) => SessionId.Parse(SessionIds.Canonical(candidate)) == session;
        var tree = CanonicalPath.Resolve(agent.Worktree.Path);

        foreach (var entry in entries) {
            if (entry.AgentId == agent.Id || entry.State != ResumeState.Interrupted || IsTombstone(entry) || IsUnresolved(entry.AgentId)
             || !(Same(entry.VendorSession) || Same(entry.SessionId))
             || !PathComparison.Equal(CanonicalPath.Resolve(entry.Launch.WorktreePath), tree))
                continue;

            var discard = DiscardResumeEntry(entry.AgentId);
            if (!discard.Discarded) continue;

            LogInterruptedReplaced(entry.AgentId, agent.Id);
            if (discard is { LeavesResourcesToStop: true, Entry: { } discarded }) await RemoveDiscardedResourcesAsync(discarded);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Discarded interrupted agent {AgentId}: agent {Successor} runs its session in its directory")]
    partial void LogInterruptedReplaced(string agentId, string successor);

    bool IsWithdrawn(string agentId) {
        lock (_ledgerLock) return _resumeAttempts.TryGetValue(agentId, out var attempt) && attempt.Withdrawn;
    }

    /// <summary>Publishes a resumed agent and rewrites its entry unless its attempt was withdrawn, in
    /// one step under the ledger lock a withdrawal takes.</summary>
    bool TryPublishResumed(AgentInstance agent, ResumeLaunch resume, CapacityReservation capacity) {
        lock (_ledgerLock) {
            if (IsWithdrawn(resume.AttemptOf)) return false;

            resume.Agent = agent;
            if (resume.Lease is { } lease) agent.ReadinessLease = lease.Retain();
            ReplayPersistedRing(agent);
            if (resume.StartsWaiting) agent.ActivityClock.SetAwaitingInput(true);
            capacity.Publish(agent);
            if (!resume.DefersLedger) WriteResumedLedger(agent, resume.Entry);

            return true;
        }
    }

    /// <summary>Ends the runtime a withdrawn resume started before anything else learned of it.</summary>
    async Task AbandonWithdrawnResumeAsync(AgentInstance agent, TranscriptJournal? journal) {
        try {
            await agent.Runtime.TerminateAsync(ShutdownTerminateGrace);
            await agent.Runtime.DisposeAsync();
        } catch (Exception ex) {
            LogCleanupStepFailed(ex, "terminating a withdrawn resume", agent.Id);
        }

        agent.ReadCts.Dispose();
        RetireContextBridge(agent.ContextBridge, agent.ContextServer);
        await DiscardFailedLaunchJournalAsync(journal, agent.Id);
    }

    /// <summary>Every directory the startup sweep must keep for the ledger, interrupted entries included: a later
    /// manual resume needs its worktree as much as a boot candidate does. An in-place agent's directory is listed
    /// although the daemon may never delete it, because it can be a retained worktree the sweep would otherwise
    /// remove once it is clean.</summary>
    internal IReadOnlyList<string> LedgerWorktreePaths() => _ledgerWorktrees;

    static bool KeepsItsDirectory(ResumeLedgerEntry entry) => entry.Launch.Work is WorkLocation.OwnedWorktree or WorkLocation.InPlace or WorkLocation.Shared;

    /// <summary>The boot resume lane: reports the entries interrupted at boot, then launches the
    /// candidates at most <see cref="DaemonConfig.ResumeConcurrency"/> at a time. Never throws.</summary>
    internal async Task ResumeOnBootAsync(CancellationToken stopping) {
        // A stop the daemon starts itself ends the lane's waits as the host's does.
        using var lane = CancellationTokenSource.CreateLinkedTokenSource(stopping, _shutdownCts.Token);
        var ct = lane.Token;

        // Ahead of the resumes, whose launches claim these same sources.
        await RestoreRecordingAsync(ct);

        try {
            foreach (var (entry, reason) in _interruptedAtBoot) LogResumeOutcome(entry.AgentId, DescribeResume(ResumeOutcome.Interrupted, reason));

            foreach (var (entry, reason) in _interruptedAtBoot.Where(i => !i.Entry.Launch.IsPrivate))
                await ReportResumeFailedAsync(entry, reason, null, ct);

            foreach (var (entry, reason) in _participantFailuresAtBoot)
                await FailParticipantAsync(entry, reason, null, ct);

            // Only now may a resume follow the failure each of these reported.
            Volatile.Write(ref _bootInterruptsReported, 1);

            if (_resumeCandidates.Values.Any(e => e.Participant is not null)) _ = ObserveDeadlineAsync(ct);

            await Task.WhenAll(_resumeOrder.Select(entry => RunResumeThroughLaneAsync(entry, ct)));
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        } catch (Exception ex) {
            LogResumeLaneFailed(ex);
        } finally {
            await SettleRecordingAsync();
        }
    }

    async Task SettleRecordingAsync() {
        if (_recorder is not { } recorder) return;

        try {
            await recorder.SettleRestoredAsync(_agents.ContainsKey);
        } catch (Exception ex) {
            LogRecordingRestoreFailed(ex);
        }
    }

    // Its own failure is its own: what it couldn't pick up costs some transcript, a lost resume costs an agent.
    async Task RestoreRecordingAsync(CancellationToken ct) {
        if (_recorder is not { } recorder) return;

        try {
            await recorder.RestoreAsync(RecordingScopeAsync, ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        } catch (Exception ex) {
            LogRecordingRestoreFailed(ex);
        }
    }

    /// <summary>How long a resume waits for the server connection, before it starts and after one drops under it. A
    /// dev server's rebuild or a deploy takes a minute or two; past this the resume runs and fails as it would have.</summary>
    internal TimeSpan ResumeConnectionWait { get; set; } = TimeSpan.FromMinutes(10);

    internal TimeSpan ResumeConnectionPoll { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>A resume leases its session and registers with the server, so it starts once the connection is up: during
    /// an outage the lease reads as unreachable and the agent would be left interrupted. A private agent does neither and
    /// does not wait.</summary>
    async Task<ResumeOutcome> ResumeWhenConnectedAsync(ResumeLedgerEntry entry, CancellationToken ct, Action back) {
        if (!entry.Launch.IsPrivate) await WaitForServerAsync(_time.GetUtcNow() + ResumeConnectionWait, ct);

        return await ResumeEntryAsync(entry, ct, back);
    }

    /// <summary>A resume's registration outlasts a server restart: it waits for the connection and is sent again when the
    /// connection drops under it. Past <see cref="ResumeConnectionWait"/> it is sent once more and fails as it would have.</summary>
    async Task<AgentRegisteredResponse> RegisterWhenConnectedAsync(
            string agentId, Func<Task<AgentRegisteredResponse>> register, CancellationToken stopped) {
        using var window = new CancellationTokenSource(ResumeConnectionWait, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(window.Token, _shutdownCts.Token, stopped);

        try {
            return await ConnectionRetry.InvokeWithConnectionRetryAsync(
                register, () => _server.IsReady, ResumeConnectionPoll, _time, _ => LogResumeWaitsForServer(agentId), linked.Token);
        } catch (OperationCanceledException) when (window.IsCancellationRequested && !_shutdownCts.IsCancellationRequested
                                                && !stopped.IsCancellationRequested) {
            return await register();
        }
    }

    async Task WaitForServerAsync(DateTimeOffset deadline, CancellationToken ct) {
        while (!_server.IsReady && _time.GetUtcNow() < deadline) await Task.Delay(ResumeConnectionPoll, _time, ct);
    }

    async Task RunResumeThroughLaneAsync(ResumeLedgerEntry entry, CancellationToken ct) {
        await ResumeLane.WaitAsync(ct);

        ResumeAttempt? attempt = null;

        try {
            lock (_ledgerLock) {
                // A stop while the entry waited for the lane withdrew it.
                if (!_resumeCandidates.ContainsKey(entry.AgentId)) return;

                attempt = new ResumeAttempt(ct, ResumeLane);
                _resumeAttempts[entry.AgentId] = attempt;
            }

            var outcome = await ResumeWhenConnectedAsync(entry, attempt.Token, attempt.ReleaseLane);
            LogResumeOutcome(entry.AgentId, DescribeResume(outcome, outcome == ResumeOutcome.Interrupted ? TryReadLedger(entry.AgentId)?.LastError : null));
        } catch (OperationCanceledException) when (attempt is not null && IsWithdrawn(entry.AgentId) && !ct.IsCancellationRequested) {
            // The withdrawal already removed the entry.
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            LogResumeFailed(ex, entry.AgentId);

            // Left resuming with no candidate, the entry would be invisible to `agent ls` and refused by
            // `agent resume` until the next boot.
            if (!_agents.ContainsKey(entry.AgentId) && !IsWithdrawn(entry.AgentId)) {
                if (entry.Participant is not null) await FailParticipantAsync(entry, ex.GetType().Name, null, CancellationToken.None);
                else InterruptEntry(entry.AgentId, ex.GetType().Name);
            }
        } finally {
            bool discarded;

            // A manual retry may already hold the id with its own candidate and attempt.
            lock (_ledgerLock) {
                if (attempt is not null && _resumeAttempts.TryGetValue(entry.AgentId, out var registered) && ReferenceEquals(registered, attempt))
                    _resumeAttempts.Remove(entry.AgentId);

                if (_resumeCandidates.TryGetValue(entry.AgentId, out var candidate) && ReferenceEquals(candidate, entry))
                    _resumeCandidates.TryRemove(entry.AgentId, out _);

                discarded = attempt?.Discarded == true;
            }

            _statusNotifier.Pulse();

            if (!_agents.ContainsKey(entry.AgentId)) await DropHeldInputAsync(entry.AgentId);

            // Whatever the attempt had started is ended by now, so nothing still runs in the worktree.
            if (discarded) await RemoveDiscardedResourcesAsync(entry);

            if (attempt is null) ResumeLane.Release();
            else attempt.ReleaseLane();
            attempt?.Dispose();
        }
    }

    /// <summary>An operator's retry of an interrupted entry: <c>resuming</c> once the entry is marked
    /// resuming and queued on the boot lane's gate, <c>not_interrupted</c> for any other state,
    /// <c>unknown</c> without an entry, and <c>blocked:&lt;reason&gt;</c> while the predecessor's process is
    /// unresolved or the entry was written by a newer daemon. A ledger that cannot be written throws and
    /// nothing is queued. The age cap and <see cref="DaemonConfig.AutoResume"/> do not apply to an explicit
    /// retry.</summary>
    internal Task<string> ResumeInterruptedAsync(string agentId, CancellationToken ct) {
        ResumeLedgerEntry resuming;

        lock (_ledgerLock) {
            if (TryReadLedger(agentId) is not { } entry) return Task.FromResult("unknown");
            // A participant's flow has healed without it by now; resuming it would add a second reviewer.
            if (entry.State != ResumeState.Interrupted || entry.Participant is not null) return Task.FromResult("not_interrupted");
            if (ResumeBlockedReason(entry) is { } blocked) return Task.FromResult($"blocked:{blocked}");

            var now = _time.GetUtcNow();
            resuming = entry with { State = ResumeState.Resuming, ResumingAt = now, LastError = null, UpdatedAt = now };

            ResumeLedger!.Write(resuming);

            _resumeCandidates[agentId] = resuming;
        }

        _statusNotifier.Pulse();
        _ = RunResumeThroughLaneAsync(resuming, _shutdownCts.Token);

        return Task.FromResult("resuming");
    }

    const string PredecessorProcessUnresolved = "predecessor_process_unresolved";

    /// <summary>Resumes each entry boot interrupted on an unresolved predecessor whose process the reaper has
    /// since proven gone, as an operator's retry would. Never throws.</summary>
    internal async Task ResumeUnblockedPredecessorsAsync() {
        if (Volatile.Read(ref _bootInterruptsReported) == 0 || _awaitingPredecessor.IsEmpty) return;

        var blocked = (_orphanReaper?.BlockedCandidates() ?? []).Select(c => c.AgentId).ToHashSet(StringComparer.Ordinal);

        foreach (var agentId in _awaitingPredecessor.Keys) {
            if (blocked.Contains(agentId) || !_awaitingPredecessor.TryRemove(agentId, out _)) continue;

            try {
                LogPredecessorResolved(agentId, await ResumeInterruptedAsync(agentId, _shutdownCts.Token));
            } catch (Exception ex) {
                LogResumeFailed(ex, agentId);
            }
        }
    }

    /// <summary>Why a retry must not run: a second process beside one the reaper could not prove gone, or a
    /// rewrite of an entry whose schema this daemon does not know.</summary>
    string? ResumeBlockedReason(ResumeLedgerEntry entry) =>
        entry.LastError == ResumeLedgerStore.NewerSchemaReason ? ResumeLedgerStore.NewerSchemaReason
      : _orphanReaper?.BlockedCandidates().Any(c => c.AgentId == entry.AgentId) == true ? PredecessorProcessUnresolved
      : null;

    /// <summary>Native resume, then kcap continue, then interrupted.</summary>
    /// <param name="back">Called once the resumed agent has published, before its readiness window.</param>
    internal async Task<ResumeOutcome> ResumeEntryAsync(ResumeLedgerEntry entry, CancellationToken ct, Action? back = null) {
        var participant = entry.Participant is not null;
        var native = entry.VendorSession is not null
                  && _runtimeFactories.TryGetValue(entry.Vendor, out var factory)
                  && (participant ? factory.SupportsReviewerRestartResume(entry.Transport, entry.Launch.Work) : factory.SupportsRestartResume(entry.Transport));

        string reason;
        int?   exitCode = null;

        if (native) {
            if (await NativeResumeAsync(entry, ct, back) is not { } failure) return ResumeOutcome.Resumed;

            (reason, exitCode) = failure;

            // The stop's own teardown ends the agent and removes what it kept.
            if (reason == StoppedDuringResume) return ResumeOutcome.Stopped;

            // A start the shutdown or a withdrawal cancelled is no failed attempt.
            ct.ThrowIfCancellationRequested();

            if (participant) {
                if (IsWithdrawn(entry.AgentId)) return ResumeOutcome.Stopped;

                await FailParticipantAsync(entry, reason, exitCode, ct);

                return ResumeOutcome.Interrupted;
            }

            if (RecordFailedAttempt(entry, LastErrorOf(reason, exitCode)) is not { } failed) return ResumeOutcome.Stopped;

            entry = failed;
        } else if (ResolveAccount(entry.Vendor, accountId: null, entry.Launch).Refusal is { } refusal) {
            reason = refusal;

            if (RecordFailedAttempt(entry, reason) is not { } failed) return ResumeOutcome.Stopped;

            entry = failed;
        } else {
            reason = NativeResumeUnsupported;
        }

        // A participant continued under a new id would be an agent its flow does not know.
        if (participant) {
            await FailParticipantAsync(entry, reason, exitCode, ct);

            return ResumeOutcome.Interrupted;
        }

        // A continuation resolves the same recorded account, so it would be refused too; a session without its lease may
        // be being handed off, and a continuation would take it over a second time; and a run the server saw end must not
        // be revived under a new agent id.
        if (!reason.StartsWith(AccountResolution.Unavailable, StringComparison.Ordinal)
         && reason is not (SourceReservedReason or SourceLeaseUnreachableReason or SourceLeaseLostReason or RuntimeUnstoppedReason
                        or ResumeInPlaceRefusals.DirectoryNotAllowed or ResumeInPlaceRefusals.StoreChanged or RunEndedRefusal)
         && !reason.StartsWith(SourceLeaseRefusedReason, StringComparison.Ordinal)) {
            var outcome = await ContinueEntry(entry, reason, ct);
            if (outcome != ResumeOutcome.Interrupted) return outcome;
            if (IsWithdrawn(entry.AgentId)) return ResumeOutcome.Stopped;
        }

        InterruptEntry(entry.AgentId, LastErrorOf(reason, exitCode));
        // A refused id's status would overwrite the failure the server recorded, and an unstopped runtime is not ended.
        if (!entry.Launch.IsPrivate && reason is not (RegistrationRefusedReason or RunEndedRefusal or RuntimeUnstoppedReason))
            await ReportResumeFailedAsync(entry, reason, exitCode, ct);

        return ResumeOutcome.Interrupted;
    }

    static string LastErrorOf(string reason, int? exitCode) =>
        exitCode is { } code ? $"{reason} (exit code {code})" : reason;

    /// <summary>Relaunches the entry under its own agent id. Null when it registered and its runtime
    /// stayed alive through <see cref="DaemonConfig.ResumeReadinessWindow"/>, else why not.</summary>
    async Task<(string Reason, int? ExitCode)?> NativeResumeAsync(ResumeLedgerEntry entry, CancellationToken ct, Action? back) {
        ct.ThrowIfCancellationRequested();

        using var admission = _admission.TryAdmit();
        if (admission is null) return ("daemon_renaming", null);

        using var hold = BeginLaunchHold();

        var input = new LaunchConsentInput(
            entry.Launch.RequesterUserId, RequesterIsOwner: false, LaunchConsentEngine.KindToken(entry.Participant?.Kind ?? LaunchKind.Default),
            entry.Launch.RepoPath, entry.Vendor, entry.Launch.RequesterDisplay);
        var consent = _consentGate.GrantResume(entry.AgentId, input, entry.Launch.ConsentSource ?? "");

        // An agent with nothing in flight comes back waiting: a nudge would start a turn nobody asked for. A participant
        // always gets its nudge, which is how it learns it was relaunched mid-flow. A group member never does: its group
        // gives it every turn, and would read the nudge as the user's message.
        var grouped = entry.Participant is null && entry.Launch.ContextTools is not null;
        var silent  = entry.Participant is null && (entry.AwaitingInput == true || grouped)
                   && _runtimeFactories.TryGetValue(entry.Vendor, out var factory) && factory.ResumesIdleWithoutPrompt(entry.Transport);
        // Authorized again, as the in-place launch was: the directory may have been replaced while the daemon was down.
        if (entry.Launch.Work == WorkLocation.InPlace) {
            var authorized = await new BorrowAuthorizer(_config).AuthorizeBorrowAsync(entry.Launch.WorktreePath);
            if (!authorized.Allowed || authorized.CanonicalCwd != entry.Launch.WorktreePath) return (ResumeInPlaceRefusals.DirectoryNotAllowed, null);

            // And under the store it was recorded with: a vendor with no default directory would otherwise resume against
            // whatever store it has now.
            if (StoreRefusal(entry.Vendor, entry.Launch.AccountId, entry.Launch.AccountDirectory) is { } storeRefusal)
                return (storeRefusal, null);
        }

        // The lease a hand-off takeover would need, held until the readiness window passes, so the session is not taken
        // over from under the agent re-registering on it.
        string? leaseToken = null;
        // A private agent never registers, so the server knows no session to lease and would refuse it.
        if (entry.Participant is null && !entry.Launch.IsPrivate && entry.SessionId is { } leasedSession) {
            switch (await BeginSourceResumeAsync(leasedSession, ct)) {
                case HandoffBeginResult.Unreachable:
                    return (SourceLeaseUnreachableReason, null);
                case HandoffBeginResult.Answered { Admission.Refusal: SourceReservedReason }:
                    return (SourceReservedReason, null);
                case HandoffBeginResult.Answered { Admission.Token: { } token }:
                    leaseToken = token;
                    break;
                case HandoffBeginResult.Answered { Admission.Refusal: var refused }:
                    return ($"{SourceLeaseRefusedReason}: {refused}", null);
            }
        }
        var lease = leaseToken is not null ? KeepSourceLease(leaseToken, entry.SessionId!) : null;
        // Once the agent publishes it holds the lease alone, so its stop ends the lease before the server hears of it.
        IAsyncDisposable? ownHold = lease;

        // A member's cut turn is still its group's turn in flight, which only an answer settles. A member resumes with no
        // prompt whatever its runtime, so it comes back waiting: a runtime that starts no turn on its own would otherwise
        // read as working until the group next writes to it.
        var resume  = new ResumeLaunch(entry, ResumedWorktree(entry)) { Token = ct, StartsWaiting = silent || grouped, Lease = lease, RerunsCutTurn = grouped, WaitsForServer = true };

        try {
            var command = BuildResumeCommand(entry, InterruptedAt(entry), _server.CurrentConnectionId) is var built && (silent || grouped)
                ? built with { Prompt = "" }
                : built;
            var outcome = await LaunchAdmittedAsync(command, consent, hold, resume, cancel: CancellationToken.None); // the resume's own token ends its start

            if (resume.Agent is not null && Interlocked.Exchange(ref ownHold, null) is { } handed) await handed.DisposeAsync();

            if (resume.Agent is null && IsWithdrawn(entry.AgentId)) return (StoppedDuringResume, null);

            // With no live runtime left, a lease lost while the launch ran may already have let a hand-off in, so no
            // continuation may follow; a live one is settled below once it is confirmed gone.
            // A captured survivor outranks a disposed runtime's HasExited, which can read true while its process lives.
            if (lease?.IsLost == true && resume.Survivor is null && resume.Agent?.Runtime is not { HasExited: false })
                return (SourceLeaseLostReason, null);

            if (resume.AccountRefusal is { } refusal) return (refusal, null);

            // The server holds no live entry under this id, so the resume goes on under a new one, unless a stop
            // came first: it gave up the worktree, and the teardown has removed it.
            if (resume.RefusedRegistration is { } registrationRefusal) {
                if (resume.Agent?.StopRequested == true) return (StoppedDuringResume, null);

                // The server holds no live agent on the source, so only the lease fences a runtime that will not die, and a
                // continuation would run beside it.
                if (resume.Survivor is { } survivor) {
                    LogInPlaceRetireUnconfirmed(entry.AgentId);
                    lease?.KeepUntilExit(survivor);

                    return (RuntimeUnstoppedReason, null);
                }

                return registrationRefusal == RunEndedRefusal ? (RunEndedRefusal, null) : (RegistrationRefusedReason, null);
            }

            if (outcome.Kind == CommandOutcomeKind.LaunchRejected)
                return (outcome.RejectReason == CommandRejectedReason.DaemonCapacity ? "daemon_capacity" : "launch_rejected", null);

            if (resume.Agent is not { } agent) return ("runtime_exited", null);

            back?.Invoke();

            var survived = outcome.Kind == CommandOutcomeKind.LaunchExecuted && await SurvivesReadinessAsync(agent, ct, judgeTranscript: true);

            if (agent.StopRequested) return (StoppedDuringResume, null);

            // A lapsed lease may already have let a hand-off take the session over, so the resume fails once its runtime is
            // gone. One that will not die stays registered on the source, which refuses a takeover, and carries on.
            if (lease?.IsLost == true) {
                if (await TerminateConfirmedAsync(agent)) return (SourceLeaseLostReason, null);

                LogInPlaceRetireUnconfirmed(agent.Id);
            } else if (!survived) {
                // Settled as failed, and so continued, only once the runtime is gone; until then the lease fences it.
                if (!await TerminateConfirmedAsync(agent) && SurvivorOf(agent) is { } survivor) {
                    LogInPlaceRetireUnconfirmed(agent.Id);
                    lease?.KeepUntilExit(survivor);

                    return (RuntimeUnstoppedReason, null);
                }

                // A refused transcript's first turn was never sent, so kcap continue repeats nothing; still pending its
                // resume, the teardown keeps the worktree for it.
                return TranscriptRefused(agent) ? (TranscriptRefusedReason, null) : ("runtime_exited", agent.Runtime.ExitCode);
            }

            lock (_ledgerLock) {
                // A shutdown that began meanwhile has marked the agent for its own resume.
                if (!agent.IsCleanupStarted && !_shutdownCts.IsCancellationRequested) agent.ResumePending = false;
            }

            await ReleaseHeldInputAsync(entry.AgentId);
            if (silent && !grouped) _ = NudgeIfWorkWasLostAsync(agent, entry);

            return null;
        } finally {
            // A stop inside the readiness window let go of the agent's hold already.
            if (resume.Agent is { } published) await ReleaseReadinessHoldAsync(published);
            if (ownHold is not null) await ownHold.DisposeAsync();
        }
    }

    async Task ReleaseReadinessHoldAsync(AgentInstance agent) {
        IAsyncDisposable? held;
        lock (_ledgerLock) {
            held                 = agent.ReadinessLease;
            agent.ReadinessLease = null;
        }

        if (held is not null) await held.DisposeAsync();
    }

    /// <summary>Scans for lost work, half a readiness window apart: a slow start writes its notices, and discovery links
    /// the transcript, after that window. An idle agent has nothing to find, so the looking has to end.</summary>
    internal const int LostWorkScans = 12;

    /// <summary>An agent back with no turn stays idle even when the restart cut off its background work, because its
    /// vendor records that and starts no turn on it. Asked once the agent is back, so it also covers what the
    /// predecessor could not see at its stop: background shells, and an older daemon's record of a waiting agent. A
    /// failed nudge leaves a resume that succeeded standing. Never throws: it runs unobserved, since a delivery lasts
    /// as long as any dialog on screen and the resume must not hold its lane slot for that long.</summary>
    async Task NudgeIfWorkWasLostAsync(AgentInstance agent, ResumeLedgerEntry entry) {
        try {
            if (!_runtimeFactories.TryGetValue(entry.Vendor, out var factory)) return;

            for (var scan = 1; ; scan++) {
                if (!agent.ActivityClock.AwaitingInput || agent.IsCleanupStarted) return;
                if (factory.ReportsLostWork(agent.TranscriptPath) || agent.Runtime.LostWorkAtResume) break;
                if (scan == LostWorkScans) return;

                await Task.Delay(_config.ResumeReadinessWindow / 2, _time, _shutdownCts.Token);
            }

            var outcome = await DeliverInputAsync(agent, ResumeNudge.Build(InterruptedAt(entry), entry.Launch.Prompt), attachmentIds: null, onlyIfWaiting: true);
            if (outcome.Kind == InputDeliveryKind.Delivered) LogResumeNudgedLostWork(agent.Id);
            else LogResumeNudgeDropped(null, agent.Id, outcome.Error ?? outcome.Reason ?? "");
        } catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested) {
            // The vendor's record stands until a turn answers it, so the next resume finds it.
        } catch (Exception ex) {
            LogResumeNudgeDropped(ex, agent.Id, "fault");
        }
    }

    /// <summary>Test-only: invoked before each wait of the readiness window, after the launch has returned and the agent
    /// has passed that poll's checks. Null in production. No timer can place an exit there: on a loaded machine it lands
    /// inside the launch instead.</summary>
    internal Action<AgentInstance>? ReadinessPollHookForTest;

    /// <summary>Whether the resumed runtime is still running, and still this agent, once the readiness
    /// window has passed since it published. <paramref name="judgeTranscript"/> also fails it unless the
    /// server has accepted the session it reopened by then, and the vendor has reopened it.</summary>
    async Task<bool> SurvivesReadinessAsync(AgentInstance agent, CancellationToken ct, bool judgeTranscript = false) {
        var started = _time.GetTimestamp();

        while (IsLiveAs(agent) && !(judgeTranscript && TranscriptRefused(agent))) {
            var left = _config.ResumeReadinessWindow - _time.GetElapsedTime(started);

            if (left <= TimeSpan.Zero) {
                if (!judgeTranscript) return true;
                if (agent.TryRefuseReopenedTranscript()) return false;

                return await VendorReopenedAsync(agent, ct);
            }

            ReadinessPollHookForTest?.Invoke(agent);
            await Task.Delay(left < ReadinessPoll ? left : ReadinessPoll, _time, ct);
        }

        return false;
    }

    bool IsLiveAs(AgentInstance agent) =>
        !agent.Runtime.HasExited && _agents.TryGetValue(agent.Id, out var live) && ReferenceEquals(live, agent);

    /// <summary>The longest a vendor may take to prove a reopen. Only agy proves it with a turn, so its launch
    /// deadline is the bound; one that never released its first turn would otherwise hold the resume lane.</summary>
    TimeSpan ReopenBound => TimeSpan.FromSeconds(Math.Max(1, _config.AntigravityReviewerLaunchTimeoutSeconds));

    /// <summary>A vendor that proves the reopen only with its first turn can do so after the readiness window, so a
    /// late, failed or never-proven reopen still fails the resume rather than ending the agent after it was judged
    /// resumed.</summary>
    async Task<bool> VendorReopenedAsync(AgentInstance agent, CancellationToken ct) {
        if (agent.Runtime is not IAcpTranscriptSource { Reopened: true } transcript) return true;

        try {
            await transcript.Reopening.WaitAsync(ReopenBound, _time, ct);
        } catch (Exception) when (!ct.IsCancellationRequested) {
            return false;
        }

        return IsLiveAs(agent);
    }

    const string SupersededReason = "superseded";

    internal const string SourceReservedReason = "source_reserved";

    internal const string SourceLeaseUnreachableReason = "source_lease_unreachable";

    const string RuntimeUnstoppedReason = "runtime_unstopped";

    const string SourceLeaseRefusedReason = "source_lease_refused";

    /// <summary>A begin that did not reach the server is retried for <see cref="HandoffSuccessorWindow"/>; a server
    /// that never answers leaves the session unfenced, so neither the resume nor a continuation may go on.</summary>
    async Task<HandoffBeginResult> BeginSourceResumeAsync(string session, CancellationToken ct) {
        var deadline = _time.GetUtcNow() + HandoffSuccessorWindow;

        while (true) {
            var begin = await BeginSourceResumeOnceAsync(session, deadline - _time.GetUtcNow(), ct);
            if (begin is not HandoffBeginResult.Unreachable || _time.GetUtcNow() + HandoffSuccessorRetry > deadline) return begin;

            await Task.Delay(HandoffSuccessorRetry, _time, ct);
        }
    }

    /// <summary>A call the server holds open past the window reads as unreachable; the caller's own cancellation still
    /// throws.</summary>
    async Task<HandoffBeginResult> BeginSourceResumeOnceAsync(string session, TimeSpan left, CancellationToken ct) {
        if (left <= TimeSpan.Zero) return new HandoffBeginResult.Unreachable();

        using var window = new CancellationTokenSource(left, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, window.Token);

        try {
            return await _server.BeginSourceResumeAsync(session, linked.Token).WaitAsync(linked.Token);
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            return new HandoffBeginResult.Unreachable();
        }
    }

    internal TimeSpan ContinueSummaryBudget { get; set; } = TimeSpan.FromSeconds(10);

    string ServerBase => _config.ServerUrl.TrimEnd('/');

    /// <summary>Starts a fresh agent under a new id in the entry's worktree and, once it has stayed alive
    /// through <see cref="DaemonConfig.ResumeReadinessWindow"/>, hands it the worktree and ends the entry's
    /// agent and session as superseded; the successor's session takes over the old one's work items and
    /// plans once its id is known. Until that handover the entry keeps the worktree.
    /// <see cref="ResumeOutcome.Interrupted"/>, with nothing reported, when the successor does not launch
    /// or does not survive the window: the lane's failed-resume report is then the old agent's only end.
    /// <see cref="ResumeOutcome.Stopped"/>, with the entry left resuming, when a shutdown begins first.</summary>
    internal async Task<ResumeOutcome> ContinueEntryAsync(ResumeLedgerEntry entry, string reason, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();

        var summary = await ReadPreviousSummaryAsync(entry.SessionId, ct);
        var prompt  = ContinuePrompt.Build(entry.Launch.Prompt, entry.SessionId, reason, summary, InterruptedAt(entry));

        var launch   = await LaunchContinuationAsync(entry, Guid.NewGuid().ToString("N"), prompt, ct);
        var agent    = launch?.Agent;
        var survived = false;

        if (agent is not null) {
            try {
                survived = await SurvivesReadinessAsync(agent, ct);
            } catch (OperationCanceledException) when (IsWithdrawn(entry.AgentId)) {
                // Handled with any other withdrawal below.
            }
        }

        if (survived && TryHandOverContinuation(entry, launch!.Entry, agent!)) {
            ReleaseResumeState(entry.Vendor, entry.AgentId);
            await ReportSupersededAsync(entry, reason, ct);
            if (entry.SessionId is { } previous) StartContinuationTakeover(agent!, previous);

            return ResumeOutcome.Continued;
        }

        if (IsWithdrawn(entry.AgentId)) {
            if (agent is not null) await StopAgentCoreAsync(agent);

            return ResumeOutcome.Stopped;
        }

        // A start the shutdown cancelled is no failed continuation: the entry stays resumable.
        ct.ThrowIfCancellationRequested();

        if (agent is null) return ResumeOutcome.Interrupted;

        // A stop of the successor itself ends the agent it continued too.
        if (agent.StopRequested) {
            DeleteLedger(entry.AgentId);
            ReleaseResumeState(entry.Vendor, entry.AgentId);
            await ReportSupersededAsync(entry, reason, ct);

            return ResumeOutcome.Stopped;
        }

        return _shutdownCts.IsCancellationRequested ? ResumeOutcome.Stopped : ResumeOutcome.Interrupted;
    }

    /// <summary>Gives the worktree to a successor that passed readiness: its own entry is written and
    /// the continued one deleted in one step under the ledger lock, so a stop or a shutdown sees one owner.</summary>
    bool TryHandOverContinuation(ResumeLedgerEntry entry, ResumeLedgerEntry successor, AgentInstance agent) {
        lock (_ledgerLock) {
            if (IsWithdrawn(entry.AgentId) || agent.IsCleanupStarted || agent.StopRequested || _shutdownCts.IsCancellationRequested)
                return false;

            agent.ResumePending = false;
            WriteResumedLedger(agent, successor);
            DeleteLedger(entry.AgentId);

            return true;
        }
    }

    /// <summary>A private agent was never registered, and a refused one has no live entry left on the server:
    /// neither has an agent to end, and a status for the refused id could overwrite the failure it recorded.</summary>
    Task ReportSupersededAsync(ResumeLedgerEntry entry, string reason, CancellationToken ct) =>
        entry.Launch.IsPrivate || reason == RegistrationRefusedReason
            ? Task.CompletedTask
            : _server.ReportAgentEndedForShutdownAsync(entry.AgentId, entry.SessionId, "Completed", SupersededReason, null, runInstanceId: null, ct);

    /// <summary>Runs the takeover off the lane, once, as soon as the successor's session exists and the
    /// session it continues is known: either may come first. A terminal agent's pinned id names no
    /// session until its transcript is found, so its takeover waits for discovery.</summary>
    void StartContinuationTakeover(AgentInstance agent, string? previousSession = null) {
        string previous, current;

        lock (_ledgerLock) {
            if (previousSession is not null) agent.ContinuedFromSessionId = previousSession;
            if (agent.ContinuedFromSessionId is not { } from || agent.SessionId is not { } own) return;
            if (agent.Runtime is not IAcpTranscriptSource && agent.TranscriptPath is null) return;

            agent.ContinuedFromSessionId = null;
            (previous, current) = (from, own);
        }

        _ = TakeOverAsync(agent.Id, previous, current, _shutdownCts.Token);
    }

    /// <summary>The successor's launch once its agent is published, or null when it did not launch. It
    /// keeps its pending resume and writes no entry until the handover, so its teardown leaves the
    /// worktree to the entry it continues.</summary>
    async Task<ResumeLaunch?> LaunchContinuationAsync(ResumeLedgerEntry entry, string agentId, string prompt, CancellationToken ct) {
        using var admission = _admission.TryAdmit();
        if (admission is null) return null;

        using var hold = BeginLaunchHold();

        var input = new LaunchConsentInput(
            entry.Launch.RequesterUserId, RequesterIsOwner: false, LaunchConsentEngine.KindToken(LaunchKind.Default),
            entry.Launch.RepoPath, entry.Vendor, entry.Launch.RequesterDisplay);
        var consent = _consentGate.GrantContinue(agentId, input, entry.Launch.ConsentSource ?? "");

        // A continuation starts a session of its own, so it takes an id of its own rather than its predecessor's.
        var kcapSessionId = KcapSessionIds.Mint();
        var successor = entry with {
            AgentId = agentId, SessionId = null, VendorSession = null, TranscriptPath = null, KcapSessionId = kcapSessionId, Attempts = 0, LastError = null, CreatedAt = _time.GetUtcNow(),
            LaunchEpoch = _daemonEpoch,
            InheritedAgentIds = [.. (entry.InheritedAgentIds ?? []), entry.AgentId],
            // The server admits a repeated hand-off begin only for the session it continued the source as.
            Launch = entry.Launch with { HandoffSource = null }
        };
        var launch  = new ResumeLaunch(successor, ResumedWorktree(entry)) { AttemptOf = entry.AgentId, DefersLedger = true, Token = ct, WaitsForServer = true };
        var cmd     = BuildResumeCommand(entry, InterruptedAt(entry), _server.CurrentConnectionId) with { AgentId = agentId, Prompt = prompt, ResumeSessionId = null, KcapSessionId = kcapSessionId };
        var outcome = await LaunchAdmittedAsync(cmd, consent, hold, launch, cancel: CancellationToken.None); // the resume's own token ends its start

        return launch.Agent is not null && outcome.Kind == CommandOutcomeKind.LaunchExecuted ? launch : null;
    }

    /// <summary>The previous session as the server summarises it, or null on any failure or after
    /// <see cref="ContinueSummaryBudget"/>: the summary only enriches the prompt.</summary>
    async Task<string?> ReadPreviousSummaryAsync(string? sessionId, CancellationToken ct) {
        if (WorkContextIds.CanonicalSessionId(sessionId) is not { } id) return null;

        using var budget = new CancellationTokenSource(ContinueSummaryBudget, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);

        try {
            using var client   = await _http.ForBackgroundAsync(linked.Token);
            using var response = await client.GetAsync($"{ServerBase}/api/sessions/{Uri.EscapeDataString(id)}/summary", linked.Token);
            if (!response.IsSuccessStatusCode) return null;

            var body = await response.Content.ReadAsStringAsync(linked.Token);

            return JsonSerializer.Deserialize(body, CapacitorJsonContext.Default.SessionSummaryDto) is { } dto
                ? ContinuePrompt.Summarize(dto)
                : null;
        } catch (Exception ex) when (!ct.IsCancellationRequested) {
            LogContinueSummaryUnavailable(ex, id);
            return null;
        }
    }

    /// <summary>Never throws: it runs unobserved.</summary>
    async Task TakeOverAsync(string agentId, string previous, string current, CancellationToken ct) {
        try {
            using var client = await _http.ForBackgroundAsync(ct);
            var result = await new SessionTakeover(new ProvenExitedLiveness(), _time)
                .RunAsync(client, ServerBase, previous, current, TakeoverAdmission.Judged, ct: ct);

            if (result is TakeoverResult.Interrupted && ct.IsCancellationRequested) return;

            LogContinueTakeover(agentId, previous, current, result switch {
                TakeoverResult.Completed { Unsuccessful: false } => "completed",
                TakeoverResult.Completed                         => "partial",
                TakeoverResult.Refused r                         => $"refused: {r.Reason}",
                TakeoverResult.Failed f                          => $"failed: {f.Reason}",
                TakeoverResult.Interrupted i                     => $"failed: interrupted ({i.Code})",
                _                                                => "unauthorized"
            });
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        } catch (Exception ex) {
            LogContinueTakeoverFailed(ex, agentId, previous);
        }
    }

    /// <summary>A participant relaunches as the reviewer it was, its certification re-checked against this
    /// connection: the predecessor's connection id no longer exists.</summary>
    static LaunchAgentCommand BuildResumeCommand(ResumeLedgerEntry entry, DateTimeOffset interruptedAt, string? connectionId) {
        var command = BuildInteractiveResumeCommand(entry, interruptedAt);

        return entry.Participant is not { } participant ? command : command with {
            Prompt                = ReviewerResumeNudge.Build(interruptedAt, participant.LastRoundInput),
            Kind                  = participant.Kind,
            McpAllowlist          = participant.McpAllowlist,
            Tools                 = participant.Tools,
            CodexPosture          = null,
            // The resume resolves the account the entry recorded; a review-flow launch naming one is refused.
            AccountId             = null,
            ReviewerCertification = participant.Certification is { } certification
                ? certification with { ExpectedDaemonConnectionId = connectionId ?? "" }
                : null
        };
    }

    static LaunchAgentCommand BuildInteractiveResumeCommand(ResumeLedgerEntry entry, DateTimeOffset interruptedAt) {
        var launch = entry.Launch;

        return new LaunchAgentCommand(
            AgentId:             entry.AgentId,
            Prompt:              ResumeNudge.Build(interruptedAt, launch.Prompt),
            Model:               launch.Model ?? "",
            Effort:              launch.Effort,
            // A scratch launch names no repository; the resumed worktree is its workspace.
            RepoPath:            launch.ScratchWorkspace == true ? "" : launch.RepoPath,
            Tools:               null,
            AttachmentIds:       null,
            Vendor:              entry.Vendor,
            FlowRunId:           launch.FlowRunId,
            FlowRole:            launch.FlowRole,
            CodexPosture:        launch is { SandboxPolicy: { } sandbox, ApprovalPolicy: { } approval }
                ? new CodexLaunchPosture(sandbox, approval, launch.ApprovalsReviewer)
                : null,
            RequesterUserId:     launch.RequesterUserId,
            RequesterDisplay:    launch.RequesterDisplay,
            AcpPermissionPreset: launch.PermissionPreset,
            ResumeSessionId:     entry.VendorSession,
            KcapSessionId:       entry.KcapSessionId,
            InactivityBoundSeconds: launch.InactivityBoundSeconds,
            PermissionMode:      launch.PermissionMode,
            Title:               launch.Title,
            // A prompt cut re-sent as the caller's title would outrank the one the session has since been given.
            TitleDerived:        launch.TitleDerived ?? true,
            AccountId:           launch.AccountId,
            ScratchWorkspace:    launch.ScratchWorkspace == true,
            ContextTools:        launch.ContextTools,
            Posture:             launch.Posture);
    }

    /// <summary>The session a launch reopens as the daemon's resume of its own agent: the vendor process restarts
    /// on the entry's vendor session. A continuation, a participant and a launch the server asked for reopen none.</summary>
    internal static string? ResumedSessionOf(ResumeLedgerEntry? resumed, string? resumeSessionId) =>
        resumed is { Participant: null, VendorSession: { } vendorSession } && resumeSessionId == vendorSession ? resumed.SessionId : null;

    /// <summary>The ledger's worktree as the launch path names it.</summary>
    static WorktreeInfo ResumedWorktree(ResumeLedgerEntry entry) {
        var launch = entry.Launch;
        var path   = launch.WorktreePath;

        if (launch.Work is WorkLocation.BorrowedCwd or WorkLocation.InPlace or WorkLocation.Shared) return WorktreeInfo.Borrowed(path);

        // An entry written before the worktree fields existed carries none of them.
        return new WorktreeInfo(
            path,
            launch.WorktreeBranch ?? $"capacitor/{Path.GetFileName(path)}",
            launch.WorktreeSourceRepo ?? launch.RepoPath,
            IsStandalone: launch.WorktreeIsStandalone ?? Directory.Exists(Path.Combine(path, ".git")),
            FetchedRef: WorktreeManager.FetchedRefFor(Path.GetFileName(path))) {
            GitRelativeCwd = launch.GitRelativeCwd,
            OwnsBranch     = launch.WorktreeOwnsBranch ?? true,
        };
    }

    /// <summary>Replays the predecessor's persisted ring into a resumed agent, then removes it.</summary>
    void ReplayPersistedRing(AgentInstance agent) {
        var path = StoreFor(agent.Id)!.RingPath(agent.Id);
        if (!File.Exists(path)) return;

        try {
            ReplayRing(agent, File.ReadAllBytes(path));
            File.Delete(path);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            LogResumeRingFailed(ex, agent.Id);
        }
    }

    /// The ledger's started_at, and the stamp an attach acknowledgement reports: both must be this value.
    static DateTimeOffset StartedAtOf(AgentInstance agent) => new(DateTime.SpecifyKind(agent.CreatedAt, DateTimeKind.Utc));

    /// <summary>Rewrites a resumed agent's entry as running under this daemon, keeping the original
    /// launch descriptor: the agent's own prompt is the nudge.</summary>
    internal void WriteResumedLedger(AgentInstance agent, ResumeLedgerEntry entry) {
        if (ResumeLedger is null) return;

        lock (_ledgerLock) {
            if (agent.IsCleanupStarted) return;

            TryWriteLedger(agent.Id, () => entry with {
                DaemonId              = _daemonId,
                DaemonInstanceId      = _config.InstanceId,
                UpdatedAt             = _time.GetUtcNow(),
                Transport             = agent.ResumeTransport,
                HasTerminal           = agent.Runtime.EmitsTerminalOutput,
                TranscriptFormat      = TranscriptFormatOf(agent),
                // A resumed Claude finds its transcript again after the spawn; until then it is the same file.
                TranscriptPath        = agent.TranscriptPath ?? entry.TranscriptPath,
                StartedAt             = StartedAtOf(agent),
                SessionId             = agent.SessionId ?? entry.SessionId,
                VendorSession         = agent.VendorSession ?? entry.VendorSession,
                State                 = ResumeState.Running,
                CutTurnId             = agent.CutTurnRecorded ? null : entry.CutTurnId,
                LastError             = null,
                PredecessorInstanceId = null,
                ResumingAt            = null,
                RunEpoch              = _daemonEpoch,
                EndCommittedAt        = null,
                EndCommittedEpoch     = null,
                EndCommittedSession   = null,
                EndCommittedSoft      = null,
                AwaitingInput         = agent.ActivityClock.NothingInFlight
            }, newRun: true);
        }
    }

    /// <summary>Null when the attempt was withdrawn: its entry is gone and must stay gone.</summary>
    ResumeLedgerEntry? RecordFailedAttempt(ResumeLedgerEntry entry, string reason) {
        var failed = entry with { Attempts = entry.Attempts + 1, LastError = reason, UpdatedAt = _time.GetUtcNow() };

        lock (_ledgerLock) {
            if (IsWithdrawn(entry.AgentId)) return null;

            TryWriteLedger(entry.AgentId, () => failed);
        }

        return failed;
    }

    void InterruptEntry(string agentId, string reason) {
        lock (_ledgerLock) {
            try {
                ResumeLedger?.MarkInterrupted(reason, e => e.AgentId == agentId);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                LogResumeLedgerFailed(ex, "interrupting", agentId);
            }
        }

        _statusNotifier.Pulse();
    }

    Task ReportResumeFailedAsync(ResumeLedgerEntry entry, string reason, int? exitCode, CancellationToken ct) =>
        _server.ReportAgentEndedForShutdownAsync(entry.AgentId, entry.SessionId, "Failed", $"resume_failed:{reason}", exitCode, runInstanceId: null, ct);

    /// <summary>A private agent's launch reports nothing to the server, failures included.</summary>
    internal Task LaunchFailedUnlessPrivateAsync(bool isPrivate, string agentId, string reason, string? details = null) =>
        isPrivate ? Task.CompletedTask : _server.LaunchFailedAsync(agentId, reason, details);

    [LoggerMessage(Level = LogLevel.Information, Message = "Continue: the summary of previous session {SessionId} is unavailable")]
    partial void LogContinueSummaryUnavailable(Exception ex, string sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Continue: agent {AgentId} session {Current} took over {Previous}: {Outcome}")]
    partial void LogContinueTakeover(string agentId, string previous, string current, string outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Continue: agent {AgentId} could not take over session {Previous}")]
    partial void LogContinueTakeoverFailed(Exception ex, string agentId, string previous);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resume ledger: the ledger could not be read; nothing resumes")]
    partial void LogResumeLedgerUnreadable(Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Resume: the server connection dropped under agent {AgentId}'s registration; sending it again once the connection is back")]
    partial void LogResumeWaitsForServer(string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resume: resuming agent {AgentId} failed")]
    partial void LogResumeFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Resume: the boot resume lane failed")]
    partial void LogResumeLaneFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Picking up what the last daemon was recording failed")]
    partial void LogRecordingRestoreFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} handed over {TranscriptPath}, which this daemon won't record: {Refusal}")]
    partial void LogHandedSourceRefused(string agentId, string transcriptPath, string refusal);

    [LoggerMessage(Level = LogLevel.Information, Message = "A terminal hook handed over {Key}, which this daemon won't record: {Refusal}")]
    partial void LogTerminalSourceRefused(string key, string refusal);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resume ledger: failed {Step} the entry for agent {AgentId}")]
    partial void LogResumeLedgerFailed(Exception ex, string step, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resume: agent {AgentId} had no ledger entry; recorded it again from the live agent")]
    partial void LogLedgerRecordedAgain(string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resume: agent {AgentId} was not marked for resume ({Result}); the shutdown ends it")]
    partial void LogNotMarkedResuming(string agentId, string result);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resume: agent {AgentId} has a session end committed, so it will not resume on its own; kept interrupted with its worktree for `kcap agent resume`")]
    partial void LogKeptInterrupted(string agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Resume: agent {AgentId} started a turn after its session end was committed; cleared the end so a restart resumes it")]
    partial void LogEndCommitCleared(string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resume ledger: failed writing the terminal ring for agent {AgentId}")]
    partial void LogResumeRingFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resume: flow participant {AgentId} was not resumed: {Reason}")]
    partial void LogParticipantNotResumed(string agentId, string reason);

    /// <summary>What became of a predecessor's agent at boot, as the boot log reports it.</summary>
    internal static string DescribeResume(ResumeOutcome outcome, string? reason) => outcome switch {
        ResumeOutcome.Resumed   => "resumed its own session",
        ResumeOutcome.Continued => "continued its work as a new agent",
        ResumeOutcome.Stopped   => "was stopped before it came back",
        _                       => reason is { Length: > 0 } ? $"was not resumed ({reason})" : "was not resumed",
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Resume: agent {AgentId}'s predecessor process is gone; retried its resume ({Result})")]
    partial void LogPredecessorResolved(string agentId, string result);

    [LoggerMessage(Level = LogLevel.Information, Message = "Resume: agent {AgentId} {Outcome}")]
    partial void LogResumeOutcome(string agentId, string outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Resume: agent {AgentId} lost background work to the restart and was nudged")]
    partial void LogResumeNudgedLostWork(string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Resume: agent {AgentId} lost background work but its nudge was dropped: {Reason}")]
    partial void LogResumeNudgeDropped(Exception? ex, string agentId, string reason);
}
