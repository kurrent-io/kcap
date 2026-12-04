using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Handoff;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services;

/// <summary>
/// Captures LaunchFailedAsync calls and no-ops the other server-side methods
/// so the orchestrator's launch flow doesn't touch a real SignalR connection.
/// </summary>
sealed class CaptureServerConnection : ServerConnection {
    readonly DaemonConfig _config;

    public CaptureServerConnection(DaemonConfig? config = null)
        : this(config ?? new() { Name = "test", ServerUrl = "http://127.0.0.1:1" }, 0) { }

    CaptureServerConnection(DaemonConfig config, int _) : base(
            config, new FixedCredentialSource(), NullLoggerFactory.Instance, NullLogger<ServerConnection>.Instance, TimeProvider.System) =>
        _config = config;

    public            string?                               ConnectionIdForTest { get; set; } = "connection-1";
    internal override string?                               CurrentConnectionId => ConnectionIdForTest;
    readonly List<(string AgentId, string Reason)> _launchFailedCalls = [];

    /// <summary>The details each <see cref="LaunchFailedAsync"/> carried, in call order.</summary>
    public List<(string AgentId, string? Details)> LaunchFailedDetails { get; } = [];

    /// <summary>A snapshot: the orchestrator reports a failed launch from its own tasks, so a test
    /// reading this while an agent is still winding down must not enumerate a list being appended.</summary>
    public IReadOnlyList<(string AgentId, string Reason)> LaunchFailedCalls {
        get { lock (_launchFailedCalls) return [.. _launchFailedCalls]; }
    }

    /// <summary>When set, LaunchFailedAsync still RECORDS the call (so a test can assert the
    /// send was attempted) but returns a faulted task — for the finalizer's verdict-report
    /// fault-containment test (a report fault must never skip CleanupAgentAsync/unregister).</summary>
    public Exception? LaunchFailedThrow { get; init; }

    /// <summary>Completed the instant LaunchFailedAsync is entered (after recording the call) —
    /// lets a test prove the finalizer is genuinely INSIDE its verdict-report await, so a
    /// concurrent status emitter (reconnect re-registration) can be driven in exactly that
    /// window.</summary>
    public TaskCompletionSource? LaunchFailedEntered { get; init; }

    /// <summary>When set, LaunchFailedAsync awaits this task before returning — holding the
    /// finalizer's report open so a concurrent emission can race it deterministically.</summary>
    public TaskCompletionSource? LaunchFailedGate { get; init; }

    /// <summary>When set, EndAgentSessionAsync blocks until this token is cancelled,
    /// simulating a session-end call stuck waiting for a SignalR reconnect.</summary>
    public CancellationTokenSource? EndSessionBlockUntil { get; init; }

    /// <summary>Reasons passed to EndAgentSessionAsync, in call order.</summary>
    public List<string> EndSessionReasons { get; } = [];

    int _registerDaemonCalls;

    /// <summary>Full daemon re-registrations requested (the capability self-heal's
    /// <c>ReRegisterAsync</c> lands here). No-op'd: there is no hub to register with.</summary>
    public int RegisterDaemonCalls => Volatile.Read(ref _registerDaemonCalls);

    public Exception? RegisterDaemonThrow { get; set; }

    internal override Task RegisterDaemonAsync(RegistrationAttempt attempt) {
        Interlocked.Increment(ref _registerDaemonCalls);
        if (RegisterDaemonThrow is { } ex) return Task.FromException(ex);
        attempt.Sending(_config.Advertisement);
        attempt.Accept();
        return Task.CompletedTask;
    }

    /// <summary>The server's answer to each capability update; unset, the server lacks the method, so every refresh
    /// falls back to a full re-registration.</summary>
    public Func<DaemonCapabilitiesUpdate, DaemonCapabilitiesUpdateResponse?>? CapabilityUpdate { get; set; }

    public ConcurrentQueue<DaemonCapabilitiesUpdate> CapabilityUpdates { get; } = new();

    internal override Task<DaemonCapabilitiesUpdateResponse?> InvokeUpdateCapabilitiesRawAsync(DaemonCapabilitiesUpdate update) {
        CapabilityUpdates.Enqueue(update);

        return CapabilityUpdate is { } answer
            ? Task.FromResult(answer(update))
            : Task.FromException<DaemonCapabilitiesUpdateResponse?>(new Microsoft.AspNetCore.SignalR.HubException(
                $"Failed to invoke '{UpdateCapabilitiesMethod}' due to an error on the server. HubException: Method does not exist."));
    }

    /// <summary>Every reply forwarded to the hub's <c>PostGroupChatReply</c>; each is accepted.</summary>
    public ConcurrentQueue<Core.GroupChats.GroupChatReplyRequest> GroupChatReplies { get; } = new();

    internal override Task<Core.GroupChats.GroupChatReplyResponse> InvokePostGroupChatReplyRawAsync(
            Core.GroupChats.GroupChatReplyRequest request, CancellationToken ct) {
        GroupChatReplies.Enqueue(request);

        return Task.FromResult(new Core.GroupChats.GroupChatReplyResponse(Core.GroupChats.GroupChatReplyOutcomes.Accepted, null));
    }

    int _contextSeedReads;

    /// <summary>Seed pages requested; each read fails as from a server without the method.</summary>
    public int ContextSeedReads => Volatile.Read(ref _contextSeedReads);

    internal override Task<Core.ContextLog.ContextSeedPage> InvokeReadContextSeedRawAsync(
            Core.ContextLog.ContextSeedReadRequest request, CancellationToken ct) {
        Interlocked.Increment(ref _contextSeedReads);

        return Task.FromException<Core.ContextLog.ContextSeedPage>(new Microsoft.AspNetCore.SignalR.HubException(
            "Failed to invoke 'ReadContextSeed' due to an error on the server. HubException: Method does not exist."));
    }

    /// <summary>The server's answer to each takeover begin, which may throw as the hub would; unset, the server
    /// lacks the method.</summary>
    public Func<string, string, HandoffTakeoverAdmission?>? BeginHandoff { get; set; }

    /// <summary>The server's answer to each lease renewal; unset, every renewal succeeds.</summary>
    public Func<string, CancellationToken, Task<bool>>? RenewHandoff { get; set; }

    public ConcurrentQueue<(string Source, string Successor, HandoffTakeoverAdmission? Admission)> HandoffBegins { get; } = new();
    public ConcurrentQueue<string> HandoffRenews { get; } = new();
    public ConcurrentQueue<string> HandoffEnds   { get; } = new();

    internal override Task<HandoffTakeoverAdmission?> InvokeBeginHandoffTakeoverRawAsync(string source, string successor, CancellationToken ct) {
        HandoffTakeoverAdmission? admission = null;
        try {
            if (BeginHandoff is null)
                throw new Microsoft.AspNetCore.SignalR.HubException(
                    $"Failed to invoke '{BeginHandoffTakeoverMethod}' due to an error on the server. HubException: Method does not exist.");

            admission = BeginHandoff(source, successor);
        } finally {
            HandoffBegins.Enqueue((source, successor, admission));
        }

        return Task.FromResult(admission);
    }

    /// <summary>The server's answer to each restart-resume lease begin, which may throw as the hub would; unset, the
    /// server lacks the method.</summary>
    public Func<string, HandoffTakeoverAdmission?>? BeginResume { get; set; }

    public ConcurrentQueue<string> ResumeBegins { get; } = new();

    /// <summary>When set, the lease call never completes, as a server holding the invocation open would.</summary>
    public bool BeginResumeHangs { get; init; }

    internal override Task<HandoffTakeoverAdmission?> InvokeBeginSourceResumeRawAsync(string sessionId, CancellationToken ct) {
        ResumeBegins.Enqueue(sessionId);
        if (BeginResumeHangs) return new TaskCompletionSource<HandoffTakeoverAdmission?>().Task;

        return BeginResume is { } answer
            ? Task.FromResult(answer(sessionId))
            : throw new Microsoft.AspNetCore.SignalR.HubException(
                "Failed to invoke 'BeginSourceResume' due to an error on the server. HubException: Method does not exist.");
    }

    public override Task<bool> RenewHandoffTakeoverAsync(string token, CancellationToken ct) {
        HandoffRenews.Enqueue(token);

        return RenewHandoff?.Invoke(token, ct) ?? Task.FromResult(true);
    }

    /// <summary>The server's answer to each lease release; unset, every release succeeds.</summary>
    public Func<string, Task>? EndHandoff { get; set; }

    public override Task EndHandoffTakeoverAsync(string token) {
        HandoffEnds.Enqueue(token);

        return EndHandoff?.Invoke(token) ?? Task.CompletedTask;
    }

    public override async Task LaunchFailedAsync(string agentId, string reason, string? details = null) {
        lock (_launchFailedCalls) { _launchFailedCalls.Add((agentId, reason)); LaunchFailedDetails.Add((agentId, details)); }
        LaunchFailedEntered?.TrySetResult();

        if (LaunchFailedGate is { } gate) await gate.Task.ConfigureAwait(false);
        if (LaunchFailedThrow is { } ex) throw ex;
    }

    /// <summary>Every <see cref="DaemonStatusReport"/> the orchestrator sent, in order — the
    /// out-of-cycle launch-stage reports as well as any periodic tick. Lets a launch-path test
    /// inspect what the WIRE carried at each point, which is the only way to observe the
    /// handshake window (no AgentInstance exists during it).</summary>
    readonly Lock                     _statusReportGate = new();
    readonly List<DaemonStatusReport> _statusReports    = [];

    public IReadOnlyList<DaemonStatusReport> StatusReports {
        get { lock (_statusReportGate) return [.. _statusReports]; }
    }

    public int StatusReportCount { get { lock (_statusReportGate) return _statusReports.Count; } }

    public override Task DaemonStatusReportAsync(DaemonStatusReport report) {
        lock (_statusReportGate) _statusReports.Add(report);

        return Task.CompletedTask;
    }

    /// <summary>Number of times to fail AgentRegisteredAsync before succeeding (drives
    /// the bounded per-agent re-registration retry test).</summary>
    public int AgentRegisteredFailTimes { get; init; }

    /// <summary>What a failing AgentRegisteredAsync throws; a transient InvalidOperationException when unset.</summary>
    public Func<Exception>? AgentRegisteredFailure { get; init; }
    public int AgentRegisteredCallCount { get; private set; }

    /// <summary>Completed the instant AgentRegisteredAsync is entered — lets a test hold
    /// re-registration inside that await and publish a verdict there.</summary>
    public TaskCompletionSource? AgentRegisteredEntered { get; set; }

    /// <summary>When set, AgentRegisteredAsync awaits this before returning — holding the
    /// re-registration open across the AgentRegistered await.</summary>
    public TaskCompletionSource? AgentRegisteredGate { get; set; }

    /// <summary>When set, every non-failure AgentStatusChanged send checks this runtime's verdict
    /// AT SEND TIME (via the lock-synchronised ReadVerdict); if a launch-window verdict is already
    /// published, <see cref="NonFailureStatusSentAfterVerdictPublished"/> latches true — the exact
    /// "non-failure status after publication" invariant violation.</summary>
    public ITerminationVerdictSource? VerdictCaptureRuntime                     { get; set; }
    public bool                       NonFailureStatusSentAfterVerdictPublished { get; private set; }

    /// <summary>Every (agentId, model) pair the orchestrator registered — proves the AgentInstance
    /// the server sees carries the model the process actually runs (the pinned explicit-reviewer
    /// LaunchModel, not the dispatched cmd.Model).</summary>
    public List<(string AgentId, string? Model)> AgentRegisteredCalls { get; } = [];
    public List<(string AgentId, string? RepoPath)> AgentRegisteredRepoPaths { get; } = [];

    /// <summary>The applied Codex posture echoed on each registration, in call order — proves the
    /// initial registration and every reconnect re-registration report the same pair.</summary>
    public List<(string AgentId, string? Sandbox, string? Approval)> AgentRegisteredPostures { get; } = [];

    /// <summary>The runtime transport ("pty" | "app-server") echoed on each registration, in call
    /// order — proves initial and reconnect re-registration report the same value.</summary>
    public List<(string AgentId, string? Transport)> AgentRegisteredTransports { get; } = [];
    public List<(string AgentId, string? Vendor)> AgentRegisteredVendors { get; } = [];

    /// <summary>The account each registration named, in call order.</summary>
    public List<(string AgentId, string? Directory, string? AccountId, string? Label)> AgentRegisteredAccounts { get; } = [];

    /// <summary>The start title echoed on each registration, in call order.</summary>
    public List<(string AgentId, AgentStartTitle? Title)> AgentRegisteredTitles { get; } = [];
    public List<(string AgentId, string? KcapSessionId)> AgentRegisteredKcapSessionIds { get; } = [];

    /// <summary>The agent each registration says it continues, in call order.</summary>
    public List<(string AgentId, string? ContinuesAgentId)> AgentRegisteredContinues { get; } = [];

    /// <summary>The resumed session and first-announce flag each registration carries, in call order.</summary>
    public List<(string AgentId, string? ResumedSessionId, bool FirstAnnounce)> AgentRegisteredResumes { get; } = [];

    /// <summary>The server's answer per agent id; accepted when unset or null.</summary>
    public Func<string, AgentRegisteredResponse?>? RegistrationResponse { get; set; }

    public override async Task<AgentRegisteredResponse> AgentRegisteredAsync(
        string  agentId,              string? prompt, string? model, string? effort, string? repoPath,
        string? sandboxPolicy = null, string? approvalPolicy = null, string? permissionPreset = null,
        string? runtimeTransport = null, string? vendor = null, AgentStartTitle? title = null, string? continuesAgentId = null,
        string? accountDirectory = null, string? accountId = null, string? accountLabel = null,
        string? resumedSessionId = null, bool resumeFirstAnnounce = false, string? kcapSessionId = null) {
        AgentRegisteredCallCount++;
        lock (AgentRegisteredRepoPaths) AgentRegisteredRepoPaths.Add((agentId, repoPath));
        lock (AgentRegisteredContinues) AgentRegisteredContinues.Add((agentId, continuesAgentId));
        lock (AgentRegisteredResumes) AgentRegisteredResumes.Add((agentId, resumedSessionId, resumeFirstAnnounce));
        lock (AgentRegisteredTitles) AgentRegisteredTitles.Add((agentId, title));
        lock (AgentRegisteredKcapSessionIds) AgentRegisteredKcapSessionIds.Add((agentId, kcapSessionId));
        lock (AcpCallOrder) AcpCallOrder.Add($"register:{agentId}");
        lock (AgentRegisteredCalls) AgentRegisteredCalls.Add((agentId, model));
        lock (AgentRegisteredPostures) AgentRegisteredPostures.Add((agentId, sandboxPolicy, approvalPolicy));
        lock (AgentRegisteredTransports) AgentRegisteredTransports.Add((agentId, runtimeTransport));
        lock (AgentRegisteredVendors) AgentRegisteredVendors.Add((agentId, vendor));
        lock (AgentRegisteredAccounts) AgentRegisteredAccounts.Add((agentId, accountDirectory, accountId, accountLabel));

        AgentRegisteredEntered?.TrySetResult();
        if (AgentRegisteredGate is { } gate) await gate.Task.ConfigureAwait(false);

        if (AgentRegisteredCallCount <= AgentRegisteredFailTimes)
            throw AgentRegisteredFailure?.Invoke() ?? new InvalidOperationException("transient re-register failure");

        return RegistrationResponse?.Invoke(agentId) ?? AgentRegisteredResponse.Accepted;
    }

    // ── ACP bind/forward capture ────────────────────────────────────
    // Overrides the RAW hub-invoke seams (mirroring AcpServerConnectionTests' TestServerConnection)
    // rather than the higher-level gated AcpSessionStartedAsync/SendAcpEventsAsync, so every call
    // still goes through the REAL ConnectionRetry/IsReady gating the production wiring relies on.
    // IsReady is overridden to true (no real hub connection exists in these tests) so that gating
    // resolves immediately instead of hanging forever waiting for a connection that never connects.

    /// <summary>Settable so a test can hold the daemon inside its registration bracket.</summary>
    public bool Ready { get; set; } = true;

    internal override bool IsReady => Ready;

    /// <summary>Every register/bind/events call, in the exact order the orchestrator issued them —
    /// the single source of truth for the bind-ordering and teardown-ordering assertions.</summary>
    public List<string> AcpCallOrder { get; } = [];

    public List<(string AgentId, string Vendor, string AcpSessionId, string? Cwd, string? Model)> AcpSessionStartedCalls { get; } = [];
    public List<(string AgentId, string AcpSessionId, AcpEventEnvelope[] Envelopes)>              AcpEventsCalls         { get; } = [];

    /// <summary>Fires (unbounded, never blocks the caller) once per AcpSessionEvents call, carrying
    /// the 1-based call count — lets a test await "the Nth events call happened" deterministically
    /// instead of guessing with Task.Delay.</summary>
    public Channel<int> AcpEventsCallSignal { get; } = Channel.CreateUnbounded<int>();

    /// <summary>Overrides the ack a given batch receives; defaults to "fully accepted".</summary>
    public Func<AcpEventEnvelope[], AcpBatchAck>? AcpEventsAckOverride { get; init; }

    /// <summary>Set to make the raw AcpSessionEvents invoke hang until this token is cancelled —
    /// simulates a server call that never returns, for the bounded-final-drain test (mirrors
    /// EndSessionBlockUntil's pattern).</summary>
    public CancellationTokenSource? AcpEventsBlockUntil { get; init; }

    /// <summary>One-shot gate: when set, the NEXT raw AcpSessionEvents invoke awaits this task
    /// before returning (then the field is cleared) — lets a test deterministically control
    /// exactly when one specific events call completes, without racing unrelated background
    /// work (e.g. CleanupAgentAsync's own worktree removal) that would otherwise let a call
    /// "eventually" go through regardless of the ordering under test.</summary>
    public TaskCompletionSource? PendingAcpEventsGate { get; set; }

    /// <summary>One-shot gate: when set, the NEXT raw AcpSessionStarted invoke awaits this task
    /// before returning (then the field is cleared) — models a bind call still in flight across
    /// a reconnect outage (reliability fix's stale-binding-race test), independent of
    /// <c>ct</c> so the test controls exactly when the "late bind" resolves.</summary>
    public TaskCompletionSource? PendingAcpBindGate { get; set; }

    internal override async Task<AcpBindOutcome> InvokeAcpSessionStartedRawAsync(
            string                               agentId,  string            vendor, string acpSessionId, string? cwd, string? model,
            IReadOnlyDictionary<string, string>? metadata, CancellationToken ct
        ) {
        lock (AcpCallOrder) {
            AcpCallOrder.Add($"bind:{agentId}");
            AcpSessionStartedCalls.Add((agentId, vendor, acpSessionId, cwd, model));
        }

        if (PendingAcpBindGate is { } gate) {
            PendingAcpBindGate = null;
            await gate.Task;
        }

        return AcpBindOutcome.Bound;
    }

    internal override async Task<AcpBatchAck> InvokeAcpSessionEventsRawAsync(
            string agentId, string acpSessionId, AcpEventEnvelope[] envelopes, CancellationToken ct
        ) {
        int callCount;

        lock (AcpCallOrder) {
            AcpCallOrder.Add($"events:{agentId}:{string.Join(',', envelopes.Select(e => e.Seq))}");
            AcpEventsCalls.Add((agentId, acpSessionId, envelopes));
            callCount = AcpEventsCalls.Count;
        }

        if (AcpEventsBlockUntil is { } blockCts) {
            // Linked with ct (unlike a bare blockCts.Token wait) so a per-agent CTS cancellation
            // propagates through exactly like a real _hub.InvokeAsync(..., cancellationToken: ct)
            // call would (reliability fix: forwarder-cancel-on-drain-timeout relies on
            // this). A ct-driven cancellation PROPAGATES (mirrors the real hub); blockCts alone
            // is purely test cleanup (releases an otherwise-abandoned background call) and falls
            // through to a normal successful return.
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(blockCts.Token, ct);

            try {
                await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                throw;
            } catch (OperationCanceledException) {
                /* released by the test (blockCts) */
            }
        }

        // Not interlocked: the forwarder always has exactly one send in flight at a time (its
        // single-in-flight-batch design), so this test double never sees concurrent callers.
        if (PendingAcpEventsGate is { } gate) {
            PendingAcpEventsGate = null;
            await gate.Task;
        }

        AcpEventsCallSignal.Writer.TryWrite(callCount);

        return AcpEventsAckOverride?.Invoke(envelopes)
            ?? (envelopes.Length == 0 ? new AcpBatchAck(-1, -1) : new AcpBatchAck(envelopes[^1].Seq, envelopes[^1].Seq));
    }

    // ── Source-claim / confirm seams ───────────────────────────────────────────────

    /// <summary>Outcome the raw AcpSessionSourceClaim invoke returns; default Bound@token-1. A Rejected
    /// outcome models the server declining ownership.</summary>
    public AcpSourceClaimOutcome? SourceClaimOutcome { get; init; }

    /// <summary>When set, the raw AcpSessionSourceClaim invoke returns a FAULTED task (after recording) —
    /// models a pre-source-claim server whose hub method doesn't exist (method-not-found).</summary>
    public Exception? SourceClaimThrow { get; init; }

    /// <summary>Fires (unbounded) once per source-claim call.</summary>
    public Channel<int> SourceClaimSignal { get; } = Channel.CreateUnbounded<int>();

    /// <summary>Outcome the raw ConfirmSessionLaunch invoke returns; default Confirmed. A custom function
    /// sees the 1-based call count, so a test can model transient-then-terminal.</summary>
    public Func<int, AcpLaunchConfirmOutcome>? ConfirmOutcome { get; init; }

    /// <summary>Ownership tokens passed to each confirm, in order; its count fires ConfirmSignal.</summary>
    public List<long>   ConfirmTokens { get; } = [];
    public Channel<int> ConfirmSignal { get; } = Channel.CreateUnbounded<int>();

    internal override Task<AcpSourceClaimOutcome> InvokeAcpSessionSourceClaimRawAsync(
            string agentId, string acpSessionId, CancellationToken ct) {
        lock (AcpCallOrder) AcpCallOrder.Add($"sourceClaim:{agentId}");
        SourceClaimSignal.Writer.TryWrite(1);

        if (SourceClaimThrow is { } ex)
            return Task.FromException<AcpSourceClaimOutcome>(ex); // method-not-found on a pre-source-claim server

        return Task.FromResult(SourceClaimOutcome ?? new AcpSourceClaimOutcome(AcpBindOutcome.Bound, 1, -1));
    }

    internal override Task<AcpLaunchConfirmOutcome> InvokeConfirmSessionLaunchRawAsync(
            string acpSessionId, long ownershipToken, CancellationToken ct) {
        int count;
        lock (AcpCallOrder) {
            AcpCallOrder.Add($"confirm:{ownershipToken}");
            ConfirmTokens.Add(ownershipToken);
            count = ConfirmTokens.Count;
        }
        ConfirmSignal.Writer.TryWrite(count);

        return Task.FromResult(ConfirmOutcome?.Invoke(count) ?? AcpLaunchConfirmOutcome.Confirmed);
    }

    /// <summary>(AgentId, Status) pairs passed to every AgentStatusChangedAsync call, in
    /// call order — lets a test assert on the exact lifecycle transitions the orchestrator
    /// drove (e.g. Fix B/E's immediate Running flip for a no-terminal runtime).</summary>
    public List<(string AgentId, string Status)> StatusChangedCalls { get; } = [];

    /// <summary>The same calls with the session id the daemon reported alongside each status — the
    /// only place a test can see whether the FIRST status a server saw already named the session.</summary>
    public List<(string AgentId, string Status, string? SessionId)> StatusChangedWithSession { get; } = [];

    /// <summary>Thrown by every AgentStatusChangedAsync call while set.</summary>
    public Exception? StatusChangedThrow { get; set; }

    /// <summary>Every AgentStatusChangedAsync call, a thrown one included.</summary>
    public int StatusChangedAttempts => Volatile.Read(ref _statusChangedAttempts);

    int _statusChangedAttempts;

    /// <summary>While set, every AgentStatusChangedAsync call is recorded and then held until this completes;
    /// <see cref="StatusChangedEntered"/> completes once one is held.</summary>
    public TaskCompletionSource? StatusChangedGate { get; set; }

    public TaskCompletionSource StatusChangedEntered { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override Task AgentStatusChangedAsync(string agentId, string status, string? sessionId) {
        Interlocked.Increment(ref _statusChangedAttempts);

        if (StatusChangedThrow is { } ex) return Task.FromException(ex);

        // Capture BEFORE recording: was a launch-window verdict already published when this
        // non-failure status was sent? That ordering is the invariant a check-to-send race breaks.
        if (status is "Completed" or "Running" or "Starting"
         && VerdictCaptureRuntime?.ReadVerdict() is { ReapedInsideLaunchWindow: true })
            NonFailureStatusSentAfterVerdictPublished = true;

        lock (StatusChangedCalls) StatusChangedCalls.Add((agentId, status));
        lock (StatusChangedWithSession) StatusChangedWithSession.Add((agentId, status, sessionId));

        if (StatusChangedGate is not { } gate) return Task.CompletedTask;

        StatusChangedEntered.TrySetResult();

        return gate.Task;
    }

    /// <summary>Invoked when AgentUnregisteredAsync runs — the last step of
    /// CleanupAgentAsync, so a useful signal that local cleanup completed.</summary>
    public Action? OnAgentUnregistered { get; init; }

    /// <summary>Every agent id passed to AgentUnregisteredAsync, in call order. A
    /// single-flight teardown must unregister an agent exactly once even under a racing
    /// launch-catch + read-loop cleanup.</summary>
    public List<string> AgentUnregisteredCalls { get; } = [];

    public Dictionary<string, string?> AgentUnregisteredStopReasons { get; } = [];

    public Dictionary<string, bool?> AgentUnregisteredWorktreeRemoved { get; } = [];

    /// <summary>Every dropped-input report, in call order — the only place a drop reason becomes
    /// observable to anyone but this daemon's own log.</summary>
    public List<(Guid DispatchId, string AgentId, string Reason)> InputRejections { get; } = [];

    /// <summary>When set, every dropped-input report is recorded and then held until this completes.</summary>
    public TaskCompletionSource? InputRejectionGate { get; init; }

    /// <summary>Every input acknowledgement, in call order.</summary>
    public List<(Guid DispatchId, string AgentId)> InputAcks { get; } = [];

    /// <summary>Runs inside each acknowledgement, after it is recorded, with its 1-based number.</summary>
    public Action<int>? OnInputAcked { get; set; }

    public override Task SendInputAckedAsync(Guid dispatchId, string agentId) {
        int count;
        lock (InputAcks) {
            InputAcks.Add((dispatchId, agentId));
            count = InputAcks.Count;
        }
        OnInputAcked?.Invoke(count);

        return Task.CompletedTask;
    }

    public List<DaemonShutdownReport> ShutdownNotices { get; } = [];

    public Action? OnShutdownNotice { get; set; }

    public override Task ReportDaemonShuttingDownAsync(DaemonShutdownReport report) {
        lock (ShutdownNotices) ShutdownNotices.Add(report);
        OnShutdownNotice?.Invoke();

        return Task.CompletedTask;
    }

    public override Task SendInputRejectedAsync(Guid dispatchId, string agentId, string reason) {
        lock (InputRejections) InputRejections.Add((dispatchId, agentId, reason));

        return InputRejectionGate?.Task ?? Task.CompletedTask;
    }

    /// <summary>While set, every unregister fails as an unreachable server would, recording nothing.</summary>
    public Exception? AgentUnregisteredThrow { get; set; }

    /// <summary>While set, every unregister is recorded and then held until this completes; <see cref="UnregisterEntered"/>
    /// completes once one is held.</summary>
    public TaskCompletionSource? UnregisterGate { get; set; }

    public TaskCompletionSource UnregisterEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async Task AgentUnregisteredAsync(string agentId, string? stopReason = null, bool? worktreeRemoved = null) {
        if (AgentUnregisteredThrow is { } ex) throw ex;

        lock (AgentUnregisteredCalls) {
            AgentUnregisteredCalls.Add(agentId);
            AgentUnregisteredStopReasons[agentId] = stopReason;
            AgentUnregisteredWorktreeRemoved[agentId] = worktreeRemoved;
        }
        lock (AttachedCallOrder) AttachedCallOrder.Add($"unregister:{agentId}");
        OnAgentUnregistered?.Invoke();

        if (UnregisterGate is { } gate) {
            UnregisterEntered.TrySetResult();
            await gate.Task;
        }
    }

    public override Task UpdateRepoPathsAsync()
        => Task.CompletedTask;

    /// <summary>Set both to make every terminal send block until its <c>ct</c> cancels, then throw —
    /// so a send configured this way never reaches <see cref="TerminalSendGate"/> or
    /// <see cref="TerminalSends"/>, and a test that sets both alongside this is exercising only this.</summary>
    public TaskCompletionSource? SendEntered   { get; init; }
    public TaskCompletionSource? SendUnblocked { get; init; }

    /// <summary>Runs before a terminal send is recorded; a test gates or fails the send here.</summary>
    public Func<string, CancellationToken, Task>? TerminalSendGate { get; set; }

    public ConcurrentQueue<(string AgentId, byte[] Data)> TerminalSends { get; } = new();

    int _terminalSendStarts;
    public int TerminalSendStarts => Volatile.Read(ref _terminalSendStarts);

    public override async Task SendTerminalOutputAsync(string agentId, string base64Data, CancellationToken ct = default) {
        Interlocked.Increment(ref _terminalSendStarts);

        if (SendEntered is not null) {
            SendEntered.TrySetResult();

            try {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            } finally {
                SendUnblocked?.TrySetResult();
            }
        }

        if (TerminalSendGate is { } gate) await gate(agentId, ct);

        var data = Convert.FromBase64String(base64Data);
        TerminalSends.Enqueue((agentId, data));
        TerminalStream.Enqueue((agentId, Encoding.UTF8.GetString(data)));
    }

    /// <summary>Terminal output as text and sizes as <c>&lt;SIZE colsxrows&gt;</c>, in the order they arrived.</summary>
    public ConcurrentQueue<(string AgentId, string Entry)> TerminalStream { get; } = new();

    /// <summary>Holds every terminal-size send while set, until its token is cancelled.</summary>
    public TaskCompletionSource? DimensionsGate { get; set; }

    int _dimensionsSends;
    public int DimensionsSends => Volatile.Read(ref _dimensionsSends);

    public override async Task SendTerminalDimensionsAsync(string agentId, int cols, int rows, CancellationToken ct = default) {
        Interlocked.Increment(ref _dimensionsSends);

        if (DimensionsGate is { } gate) await gate.Task.WaitAsync(ct).ConfigureAwait(false);

        TerminalStream.Enqueue((agentId, $"<SIZE {cols}x{rows}>"));
    }

    /// <summary>Every (agentId, event) pair passed to AppendAgentRunEventAsync, in call order.</summary>
    public List<(string AgentId, object Event)> RunEvents { get; } = [];

    /// <summary>When set, AppendAgentRunEventAsync records the event, then fails with this.</summary>
    public Exception? RunEventThrow { get; set; }

    public override Task AppendAgentRunEventAsync(string agentId, object evt) {
        lock (RunEvents) RunEvents.Add((agentId, evt));

        return RunEventThrow is { } ex ? Task.FromException(ex) : Task.CompletedTask;
    }

    /// <summary>Every shutdown report, with the state of the token it was handed. The token matters
    /// more than the arguments: every other method on the real connection bakes in one that is
    /// already cancelled during teardown, so a report made with a cancelled token sends nothing and
    /// says nothing about it — a double that ignored the token would pass either way.</summary>
    public List<(string AgentId, string Status, string Reason, bool TokenAlreadyCancelled)> ShutdownReports { get; } = [];

    /// <summary>When set, the shutdown report blocks on this until its own token cancels — the hung
    /// server a shutdown must not wait on.</summary>
    public bool ShutdownReportHangs { get; init; }

    public List<(string AgentId, int? ExitCode)> ShutdownReportExitCodes { get; } = [];

    /// <summary>The daemon process each shutdown report's stop names as holding the run.</summary>
    public List<(string AgentId, string? RunInstanceId)> ShutdownReportRunInstances { get; } = [];

    public List<string> UpdatedTitles { get; } = [];

    internal override Task<bool> UpdateTitleAsync(string sessionId, string title, CancellationToken ct) {
        lock (UpdatedTitles) UpdatedTitles.Add(title);

        return Task.FromResult(true);
    }

    /// <summary>The agents whose shutdown report carried the session end.</summary>
    public List<string> ShutdownSessionEnds { get; } = [];

    /// <summary>The stop reason each shutdown report unregisters its agent with.</summary>
    public List<(string AgentId, string StopReason)> ShutdownUnregisterReasons { get; } = [];

    protected override async Task SendShutdownReportAsync(
            string agentId, string? sessionId, string status, string reason, int? exitCode, string? runInstanceId, bool endSession,
            string unregisterReason, CancellationToken ct) {
        lock (ShutdownReports) {
            ShutdownReports.Add((agentId, status, reason, ct.IsCancellationRequested));
            if (endSession) ShutdownSessionEnds.Add(agentId);
            ShutdownUnregisterReasons.Add((agentId, unregisterReason));
        }

        lock (ShutdownReportExitCodes) ShutdownReportExitCodes.Add((agentId, exitCode));
        lock (ShutdownReportRunInstances) ShutdownReportRunInstances.Add((agentId, runInstanceId));

        if (ShutdownReportHangs) await Task.Delay(Timeout.Infinite, ct);
        if (ShutdownReportGate is { } gate) await gate.Task.WaitAsync(ct);
    }

    /// <summary>When set, the shutdown report is recorded and then held until the gate completes.</summary>
    public TaskCompletionSource? ShutdownReportGate { get; set; }

    // ── Resolved-model report capture ──────────────────────────────────
    /// <summary>Every legacy (agentId, model) pair passed to ReportAgentResolvedModelAsync — proves
    /// the no-model / vendor-only launch keeps using the unchanged legacy channel.</summary>
    public List<(string AgentId, string Model)> ReportAgentResolvedModelCalls { get; } = [];

    /// <summary>Every explicit-model report passed to ReportExplicitReviewerModelResolvedAsync — proves
    /// an explicit-model launch reports the concrete resolved model on the dedicated v3 channel.</summary>
    public List<ExplicitReviewerModelResolvedV1> ExplicitReviewerModelReports { get; } = [];

    /// <summary>Signals each ExplicitReviewerModelResolvedAsync call (1-based count) so a test can
    /// await the fire-and-forget report deterministically instead of racing Task.Delay.</summary>
    public Channel<int> ExplicitReviewerModelReportSignal { get; } = Channel.CreateUnbounded<int>();

    public List<string> CommandReports { get; } = [];

    public override Task ReportAgentCommandsAsync(string agentId, IReadOnlyList<HostedAgentCommand> commands) {
        lock (CommandReports) CommandReports.Add(agentId);
        return Task.CompletedTask;
    }

    public List<(string AgentId, TerminalDialogDto? Dialog)> TerminalDialogReports { get; } = [];

    /// <summary>Runs as each dialog report is sent, before the next one can be.</summary>
    public Action<string, TerminalDialogDto?>? OnTerminalDialogReport { get; set; }

    /// <summary>When set, each dialog report stays in flight until this completes.</summary>
    public TaskCompletionSource? TerminalDialogReportHold { get; set; }

    public override Task ReportAgentTerminalDialogAsync(string agentId, TerminalDialogDto? dialog) {
        lock (TerminalDialogReports) TerminalDialogReports.Add((agentId, dialog));
        OnTerminalDialogReport?.Invoke(agentId, dialog);
        return TerminalDialogReportHold?.Task ?? Task.CompletedTask;
    }

    public override Task ReportAgentResolvedModelAsync(string agentId, string model) {
        lock (ReportAgentResolvedModelCalls) ReportAgentResolvedModelCalls.Add((agentId, model));

        return Task.CompletedTask;
    }

    public override Task ReportExplicitReviewerModelResolvedAsync(ExplicitReviewerModelResolvedV1 report) {
        int count;
        lock (ExplicitReviewerModelReports) {
            ExplicitReviewerModelReports.Add(report);
            count = ExplicitReviewerModelReports.Count;
        }
        ExplicitReviewerModelReportSignal.Writer.TryWrite(count);

        return Task.CompletedTask;
    }

    // ── Participant-park report capture ───────────────────────────────
    /// <summary>The ack <see cref="ReportParticipantParkedAsync"/> returns; default
    /// <see cref="ParkAck.Parked"/>. A park state-machine test sets this to drive the three branches
    /// (Parked / Rejected / Ambiguous) deterministically.</summary>
    public ParkAck ParkOutcome { get; set; } = ParkAck.Parked;

    /// <summary>Every (agentId, canonicalSessionId, reason) passed to
    /// <see cref="ReportParticipantParkedAsync"/>, in call order — lets a test assert the canonical
    /// thread id and reason the daemon reported, and (by emptiness) that a park that aborted at the
    /// claim never told the server at all.</summary>
    public List<(string AgentId, string CanonicalSessionId, string Reason)> ParkReports { get; } = [];

    /// <summary>Signalled the moment <see cref="ReportParticipantParkedAsync"/> is entered (the park
    /// report is in flight) so a test can interleave a racing child-exit/finalize in the ack-await
    /// window. Null = no signal.</summary>
    public TaskCompletionSource? ParkEntered { get; init; }

    /// <summary>Held-open gate: when set, <see cref="ReportParticipantParkedAsync"/> awaits it before
    /// returning <see cref="ParkOutcome"/>, keeping the park ack in flight while a test exercises a
    /// concurrent finalize. Null = return the ack immediately.</summary>
    public TaskCompletionSource? ParkGate { get; init; }

    public override async Task<ParkAck> ReportParticipantParkedAsync(
            string agentId, string canonicalSessionId, string reason, CancellationToken ct = default) {
        lock (ParkReports) ParkReports.Add((agentId, canonicalSessionId, reason));
        ParkEntered?.TrySetResult();
        if (ParkGate is { } gate) await gate.Task;

        return ParkOutcome;
    }

    protected override async Task<EndAgentSessionResult> SendEndAgentSessionAsync(string agentId, string reason) {
        EndSessionReasons.Add(reason);
        lock (AcpCallOrder) AcpCallOrder.Add($"endSession:{agentId}");

        if (EndSessionBlockUntil is { } cts) {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cts.Token); } catch (OperationCanceledException) {
                /* released by the test */
            }
        }

        return new EndAgentSessionResult();
    }

    public override Task<PermissionDecision> RequestPermissionAsync(
            string            sessionId,
            string?           toolName,
            JsonElement?      toolInput,
            JsonElement?      suggestions,
            CancellationToken ct = default
        ) => Task.FromResult(new PermissionDecision("deny", null, null));

    // ── Attached agents: the raw hub seams, so the real connection builds every payload ──────────

    /// <summary>Every <c>AgentRegisteredAcked</c> payload. Hosted registrations stop at the override above, so
    /// only an attached agent's reaches here.</summary>
    public List<AgentRegistered> AttachedRegistrations { get; } = [];

    /// <summary>The server's answer to each attached registration; accepted when unset or null.</summary>
    public Func<AgentRegistered, AgentRegisteredResponse?>? AttachedRegistrationAnswer { get; set; }

    /// <summary>Every attached registration and unregistration, in the order the server saw them.</summary>
    public List<string> AttachedCallOrder { get; } = [];

    /// <summary>While set, every attached registration is recorded and then held until this completes;
    /// <see cref="AttachedRegistrationEntered"/> completes once one is held.</summary>
    public TaskCompletionSource? AttachedRegistrationGate { get; set; }

    public TaskCompletionSource AttachedRegistrationEntered { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal override async Task<AgentRegisteredResponse?> InvokeAgentRegisteredAckedRawAsync(AgentRegistered registration) {
        lock (AttachedRegistrations) AttachedRegistrations.Add(registration);
        lock (AttachedCallOrder) AttachedCallOrder.Add($"register:{registration.AgentId}");

        if (AttachedRegistrationGate is { } gate) {
            AttachedRegistrationEntered.TrySetResult();
            await gate.Task;
        }

        return AttachedRegistrationAnswer?.Invoke(registration) ?? AgentRegisteredResponse.Accepted;
    }

    public List<ConfirmInputHandoverRequest> HandoverRequests { get; } = [];

    /// <summary>The server's answer to each handover request; handed over unless set.</summary>
    public Func<ConfirmInputHandoverRequest, ConfirmInputHandoverResponse?> HandoverAnswer { get; set; } =
        _ => new ConfirmInputHandoverResponse(InputHandoverOutcome.HandedOver);

    /// <summary>While set, every handover request is recorded and then held until this completes;
    /// <see cref="HandoverEntered"/> completes once one is held.</summary>
    public TaskCompletionSource? HandoverGate { get; set; }

    public TaskCompletionSource HandoverEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>What the server answers the empty dispatch a daemon asks about to learn whether it takes attached agents:
    /// drop, as such a server answers it ahead of everything else, unless set. Never in <see cref="HandoverRequests"/>.</summary>
    public Func<Task<ConfirmInputHandoverResponse?>> SteeringProbe { get; set; } =
        () => Task.FromResult<ConfirmInputHandoverResponse?>(new ConfirmInputHandoverResponse(InputHandoverOutcome.Drop));

    int _steeringProbes;

    public int SteeringProbes => Volatile.Read(ref _steeringProbes);

    internal override async Task<ConfirmInputHandoverResponse?> InvokeConfirmInputHandoverRawAsync(ConfirmInputHandoverRequest request) {
        if (request.DispatchId == Guid.Empty) {
            Interlocked.Increment(ref _steeringProbes);

            return await SteeringProbe();
        }

        lock (HandoverRequests) HandoverRequests.Add(request);

        if (HandoverGate is { } gate) {
            HandoverEntered.TrySetResult();
            await gate.Task;
        }

        return HandoverAnswer(request);
    }

    /// <summary>While set, every link, Unconfirmed and attached rejection report fails as an unreachable server would.</summary>
    public Exception? AttachedReportThrow { get; set; }

    public List<ReportInputLinkRequest> LinkReports { get; } = [];

    internal override Task InvokeReportInputLinkRawAsync(ReportInputLinkRequest request) {
        if (AttachedReportThrow is { } ex) return Task.FromException(ex);

        lock (LinkReports) LinkReports.Add(request);

        return Task.CompletedTask;
    }

    public List<ReportInputUnconfirmedRequest> UnconfirmedReports { get; } = [];

    internal override Task InvokeReportInputUnconfirmedRawAsync(ReportInputUnconfirmedRequest request) {
        if (AttachedReportThrow is { } ex) return Task.FromException(ex);

        lock (UnconfirmedReports) UnconfirmedReports.Add(request);

        return Task.CompletedTask;
    }

    public List<(Guid DispatchId, string AgentId, string Reason)> AttachedRejections { get; } = [];

    /// <summary>Whether the server recorded each attached rejection on the named agent's stream; recorded unless set.</summary>
    public Func<Guid, string, bool> AttachedRejectionRecorded { get; set; } = (_, _) => true;

    /// <summary>While set, every attached rejection fails with this, as a server whose hub method refused it would, and
    /// counts in <see cref="AttachedRejectionAttempts"/>.</summary>
    public Exception? AttachedRejectionThrow { get; set; }

    public int AttachedRejectionAttempts { get; private set; }

    internal override Task<bool> InvokeSendInputRejectedRawAsync(Guid dispatchId, string agentId, string reason) {
        AttachedRejectionAttempts++;

        if (AttachedReportThrow is { } ex) return Task.FromException<bool>(ex);
        if (AttachedRejectionThrow is { } refused) return Task.FromException<bool>(refused);

        lock (AttachedRejections) AttachedRejections.Add((dispatchId, agentId, reason));

        return Task.FromResult(AttachedRejectionRecorded(dispatchId, agentId));
    }
}
