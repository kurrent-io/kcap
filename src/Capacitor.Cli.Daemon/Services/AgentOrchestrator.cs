using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Capacitor.Cli.Daemon.Pty;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.LocalEdition;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Accounts.Readings;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Commands;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.Harness.Muse;
using Capacitor.Cli.Core.Policy;
using Capacitor.Cli.Core.Resume;
using HandoffSourceContext = Capacitor.Cli.Core.Handoff.HandoffSourceContext;
using Capacitor.Cli.Daemon.Harness.Antigravity;
using Capacitor.Cli.Daemon.Harness.Claude;
using Capacitor.Cli.Daemon.Harness.Codex;
using Capacitor.Cli.Daemon.Harness.Muse;
using Capacitor.Models.Transcripts.Harness.Claude;
using Capacitor.Cli.Core.Setup;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Core.SharedWorkspaces;
using Capacitor.Cli.Daemon.Services.ContextLog;
using Capacitor.Cli.Daemon.Services.SharedWorkspaces;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// <paramref name="Repository"/> is the main repository behind the checkout the worktree was
/// made from — a linked worktree's own .git file names it, so a borrowed reviewer and the
/// primary whose worktree it borrowed resolve to the same repository. <paramref name="Worktree"/>
/// is the checkout root the agent runs in; <paramref name="BorrowedFrom"/> the checkout root a
/// reviewer borrowed, null unless borrowed. A snapshot reviewer runs in its own copy, so its
/// Worktree and BorrowedFrom differ.
/// </summary>
internal sealed record AgentCheckout(string Repository, string Worktree, string? BorrowedFrom) {
    public static AgentCheckout Resolve(WorktreeInfo worktree, WorkLocation work, string? borrowedSnapshotSource) {
        var borrowed   = work is WorkLocation.BorrowedCwd or WorkLocation.InPlace || borrowedSnapshotSource is not null;
        // The source is a cwd for a borrow, which may sit below its checkout root.
        var sourceRoot = GitRepository.FindRoot(worktree.SourceRepo) ?? worktree.SourceRepo;
        var repository = GitRepository.ResolveMainRepoRoot(sourceRoot);
        var runsIn     = work == WorkLocation.BorrowedCwd ? sourceRoot : worktree.SnapshotRoot ?? worktree.Path;

        return new AgentCheckout(repository, runsIn, borrowed ? sourceRoot : null);
    }
}

internal record AgentInstance(
        string                  Id,
        string?                 Prompt,
        // Nullable because "no model is being reported" is a real, intentional state: a runtime that
        // cannot APPLY a caller-supplied model must not report one (see ModelSelectionLaunchPolicy).
        // Declaring it non-null while storing null there would let a consumer dereference it with no
        // warning on exactly the launches where it is absent.
        string?                 Model,
        string?                 Effort,
        string                  RepoPath,
        string                  Vendor,
        IHostedAgentRuntime     Runtime,
        WorktreeInfo            Worktree,
        CancellationTokenSource ReadCts,
        ResolvedAccount?        Account = null
    ) {
    public string?              SessionId         { get; set; }

    /// <summary>The kcap session id the launch carried or minted for the session it started in. Null for a launch that
    /// reopens a session it was not handed the id of: the server's listing supplies that one.</summary>
    public string?              KcapSessionId     { get; init; }

    /// <summary>Sessions the agent moved to after its launch, as its hooks handed them over: <see cref="SessionId"/> is
    /// the one discovery found, and a clear leaves it behind.</summary>
    public ConcurrentDictionary<string, byte> MovedTo { get; } = new(StringComparer.Ordinal);

    /// The vendor's resume id, which can be reserved before a transcript confirms SessionId.
    public string?              VendorSession     { get; set; }

    /// Set when this agent stops to be resumed by a successor daemon: teardown then keeps its
    /// worktree, attachments, MCP config, vendor launcher state, PID record and resume-ledger entry.
    public bool                 ResumePending     { get; set; }

    /// Set when a keep-agents shutdown could not mark this agent for resume and left its entry
    /// <see cref="ResumeState.Interrupted"/> instead: teardown keeps everything <see cref="ResumePending"/>
    /// keeps, so `kcap agent resume` can bring it back, but the shutdown still reports it ended.
    public bool                 KeptInterrupted   { get; set; }

    /// Teardown leaves the agent's worktree, attachments, MCP config, launcher state, PID record and
    /// resume-ledger entry for a later resume.
    public bool                 KeepsResumeState  => ResumePending || KeptInterrupted;

    /// The interrupted session this agent continues, until its own session id is known and the
    /// takeover of that session's work has started.
    public string?              ContinuedFromSessionId { get; set; }

    /// The ended session this agent was launched to hand off from, until its takeover settles.
    public HandoffSourceContext? HandoffSource { get; set; }

    /// Set by the first call that starts this agent's hand-off takeover; it runs once.
    public int HandoffTakeoverStarted;

    /// Rollouts in this agent's tree its discovery passed over because their first message does not open with its prompt.
    public int OpeningMismatches;

    /// The agent this one continues, announced on every registration so the server can follow its wake-ups here.
    public string?              ContinuesAgentId  { get; init; }

    /// The session a native resume of this agent reopened.
    public string?              ResumedSessionId  { get; init; }

    /// What every registration announces as the resumed session: only while it is still the agent's session,
    /// since the server reads it as proof the session is running again.
    public string?              AnnouncedResumedSessionId =>
        ResumedSessionId is { } resumed && SessionIds.Canonical(SessionId) == SessionIds.Canonical(resumed) ? resumed : null;

    volatile bool _resumeAnswered;

    /// Whether any registration of the resumed agent has had an answer from a server that reads it. Until then every registration is
    /// flagged as the first announcement: the server reopens the session only on a flagged one and records the
    /// incarnation on whichever arrives first, so a reconnect's re-announcement landing ahead of the launch
    /// registration must carry the flag too.
    public bool                 ResumeAnswered    { get => _resumeAnswered; set => _resumeAnswered = value; }

    /// Set once any stop has been asked of this agent; a resume still being judged then ends as stopped.
    public bool                 StopRequested     { get; set; }

    /// Who reports this run's ending: <see cref="AgentOrchestrator.RunReportUnclaimed"/>, owed by a stop,
    /// or sent. Claimed once, so a stop and the finalizer never both report it.
    public int                  RunReport;

    /// Stops in progress, under the orchestrator's ledger lock; the last to settle sends the owed report.
    public int                  StopsInFlight;

    /// Waiting edges not yet written to the resume ledger; the edge that raises it from zero starts the writer.
    public int                  UnpersistedWaitEdges;

    /// Orders a reconnect's status send against a stop's report: whichever starts its sends first is sent first.
    public readonly Lock        StatusSendGate = new();

    /// Completes once every stop has settled and the report is sent, so the finalizer ends the session
    /// only after it.
    public TaskCompletionSource StopSettled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// Completes once the stops in flight have settled and the report is sent; the first stop after that gets a new one,
    /// so a stop retried after a failed one is waited for as the first was.
    public TaskCompletionSource StopAttempt       { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// A stop marks the agent Completed as it starts, but its process can run on until the stop settles.
    public bool                 StopUnsettled     => StopRequested && !StopAttempt.Task.IsCompleted;

    /// The status a stop found when it marked the agent Completed.
    public string?              StatusBeforeStop  { get; set; }

    /// The status a client is shown: one marked Completed by a stop still under way shows what it was, so the client
    /// does not take a session that is still running for ended.
    public string               ShownStatus       =>
        this is { Status: "Completed", StopUnsettled: true, StatusBeforeStop: { } before } ? before : Status;

    int _reopenedTranscript;

    /// Whether the server records the ACP session this agent reopened. Pending until it accepts the
    /// session's first event or refuses it; one transition wins, so a held first turn is released only
    /// when the resume has not already been judged failed.
    public ReopenedTranscript ReopenedTranscript => (ReopenedTranscript)Volatile.Read(ref _reopenedTranscript);

    public void MarkReopenedTranscriptPending() =>
        Interlocked.CompareExchange(ref _reopenedTranscript, (int)ReopenedTranscript.Pending, (int)ReopenedTranscript.None);

    public bool TryAcceptReopenedTranscript() =>
        Interlocked.CompareExchange(ref _reopenedTranscript, (int)ReopenedTranscript.Accepted, (int)ReopenedTranscript.Pending)
            == (int)ReopenedTranscript.Pending;

    /// True when the transcript is refused, whether by this call or an earlier one.
    public bool TryRefuseReopenedTranscript() =>
        Interlocked.CompareExchange(ref _reopenedTranscript, (int)ReopenedTranscript.Refused, (int)ReopenedTranscript.Pending)
            is (int)ReopenedTranscript.Pending or (int)ReopenedTranscript.Refused;

    public string               Status            { get; set; } = "Starting";
    public required DateTime    CreatedAt         { get; init; }
    public required DateTime    LastOutputAt      { get; set; }
    public bool                 HasReceivedOutput { get; set; }
    public TerminalOutputBuffer OutputBuffer      { get; } = new();

    /// The usage-limit menu last matched on this agent's screen, or null when the screen does
    /// not show one. Read by the status snapshot; written only from the PTY read loop.
    public UsageLimitNoticeDto? UsageLimit { get; set; }

    /// The select dialog on this agent's screen, or null. Written only from the PTY read loop.
    public TerminalDialogDto? TerminalDialog { get; set; }

    /// The last dialog report sent to the server, which the next one waits behind; guarded by
    /// <see cref="TerminalDialogReportGate"/>.
    public Task TerminalDialogReport { get; set; } = Task.CompletedTask;
    public readonly Lock TerminalDialogReportGate = new();

    /// The compaction last started for this agent, guarded by <see cref="CompactionGate"/>.
    public RunningCompaction? Compaction { get; set; }
    public readonly Lock CompactionGate = new();

    /// The agent's own transcript — Claude's project .jsonl or Codex's rollout — resolved once
    /// by discovery and cached: the status payload and the Codex send-path probe both read it,
    /// and neither may scan a directory to do so. Null until discovery lands, and forever for a
    /// runtime that writes nothing the daemon locates.
    public string? TranscriptPath { get; set; }

    /// The daemon-written envelope journal for this launch, for the runtimes that emit envelopes.
    /// Null for a PTY runtime, which writes its own transcript and needs none.
    public TranscriptJournal? Journal { get; init; }

    /// Where a fetched attachment lands for this agent — the runtime factory's answer for this
    /// launch's <see cref="LaunchKind"/>, recorded once at construction.
    public AttachmentPlacement Placement { get; init; } = AttachmentPlacement.Worktree;

    /// <summary>The title this agent's session starts with, reported on registration. Null for an
    /// agent started with neither a title nor a prompt to derive one from.</summary>
    public AgentStartTitle? StartTitle { get; init; }

    /// <summary>The ledger launch this agent took up after a restart, by resuming or continuing it; null for any
    /// other launch. Its title is the one the work already had, and its prompt the one titles derive from: the
    /// agent's own <c>Prompt</c> is the resume nudge or the continuation's.</summary>
    public ResumeLaunchDescriptor? ResumedFrom { get; init; }

    bool _titleComputed;
    /// <summary>The status payload's display seed, computed once: the status pulse re-runs for
    /// every agent on every revision.</summary>
    public string? Title {
        get {
            if (!_titleComputed) { field = StartTitle?.Text ?? AgentStartTitle.Shorten(Prompt); _titleComputed = true; }
            return field;
        }
    }

    /// <summary>A title resolved after launch — native extraction, local generation, or the
    /// server's — which the status payload prefers over the prompt seed. Written only through
    /// <see cref="AgentOrchestrator.SetResolvedTitle"/> so the pulse cannot be forgotten.</summary>
    public string? ResolvedTitle { get; set; }

    /// <summary>Settable override of the positional <c>Model</c> above, for runtimes that only learn
    /// the running model after the handshake (Codex resolves it from its config). Written only
    /// through <see cref="AgentOrchestrator.SetResolvedModel"/> so the status pulse cannot be
    /// forgotten — the same discipline as <see cref="ResolvedTitle"/>. Initialized from the
    /// positional parameter so every existing construction site still sets it.</summary>
    public string? Model { get; set; } = Model;

    /// <summary>The harness's slash commands, learned after launch (an ACP available_commands update,
    /// a Codex skills/list, a Claude probe). Written only through
    /// <see cref="AgentOrchestrator.SetCommands"/> so the status pulse and the server report cannot be
    /// forgotten. Null until a producer reports any.</summary>
    public IReadOnlyList<HostedAgentCommand>? Commands { get; set; }

    /// <summary>Null for a harness whose composer may send any slash command.</summary>
    public ITerminalOnlyCommands? TerminalOnlyCommands { get; set; }

    /// <summary>Codex turn diagnostic: monotonic per-agent round generation for the post-send
    /// rollout-growth probe. Bumped (under the send gate, BEFORE each round's input is delivered) so
    /// a later round instantly invalidates any earlier round's probe — a probe emits a verdict only
    /// while its captured generation is still the latest, so a later round's growth can never be
    /// attributed to an earlier round even during the earlier probe's own poll. A plain field for
    /// <see cref="System.Threading.Interlocked.Increment(ref long)"/>.</summary>
    public long CodexTurnProbeGen;

    /// <summary>This agent's monotonic activity clock. One instance per launch — a relaunch gets a
    /// fresh one, never inheriting the predecessor's idle window. Built before this record exists, so
    /// the ACP runtime and the permission bridge share the same instance.</summary>
    public required AgentActivityClock ActivityClock { get; init; }

    /// <summary>The launch kind + (for a ReviewFlow launch) the flow identity,
    /// captured from <see cref="LaunchAgentCommand"/> at construction. Reported in
    /// <c>LiveAgents</c>/<c>DaemonStatusReport</c> so a restarted server can associate a surviving
    /// unassigned reviewer with its role. Defaults describe a plain (non-review-flow) launch.</summary>
    public LaunchKind           Kind              { get; init; } = LaunchKind.Default;
    public string?              FlowRunId         { get; init; }
    public string?              FlowRole          { get; init; }

    /// <summary>The server-sent per-run inactivity bound
    /// (<see cref="LaunchAgentCommand.InactivityBoundSeconds"/>), captured verbatim at launch. Null
    /// for a non-review-flow launch, a local spawn, and a launch from a server predating this field.
    ///
    /// <para><b>Nothing on the daemon enforces this</b> — it is round-scoped and this daemon is
    /// round-agnostic. Stored only because it is a live wire field; removing it would be a wire
    /// change. <see cref="AgentOrchestrator.FindReviewersToReap"/> deliberately never reads it — see
    /// that method for the regression that rule prevents. Do not reintroduce a reap keyed on it.</para></summary>
    public int?                 InactivityBoundSeconds { get; init; }

    /// <summary>Who asked for this launch (server-stamped requester user id). Null for old
    /// servers and local spawns — the supervision payload renders null as unknown.</summary>
    public string?              RequesterUserId   { get; init; }

    /// <summary>The server-stamped human-readable name for <see cref="RequesterUserId"/>. Null for
    /// old servers, local spawns, and a PID-record recovery (never persisted, best-effort only) —
    /// the supervision payload falls back to <see cref="RequesterUserId"/>, then "unknown".</summary>
    public string?              RequesterDisplay  { get; init; }

    /// <summary>The applied Codex sandbox/approval pair — the values actually passed to the vendor
    /// CLI, whether caller-selected or derived. Set only for an interactive Codex launch on a
    /// daemon-owned worktree; null everywhere else. Stored HERE (not recomputed at each send) so the
    /// initial registration and every reconnect re-registration report the same pair, which is what
    /// lets the value survive a server restart.</summary>
    public string?              SandboxPolicy     { get; init; }
    public string?              ApprovalPolicy    { get; init; }
    /// <summary>The caller-selected Codex approvals reviewer, set alongside the posture pair; null when
    /// approvals go to the user.</summary>
    public string?              ApprovalsReviewer { get; init; }

    /// <summary>The applied ACP permission preset for a hosted interactive ACP launch that carried
    /// one; null everywhere else. Stored here (like the posture pair above) so initial registration
    /// and every reconnect re-registration report the same value.</summary>
    public string?              PermissionPreset  { get; init; }

    /// <summary>The approval policy bound once at launch, from the worktree this agent runs in plus
    /// the daemon user's own file. Held for the run so every permission this agent raises is judged
    /// against the same documents the launch was reported with, whatever the files later say.
    /// Null when no provider was wired, or when the build failed.</summary>
    public PolicySnapshot?      PolicySnapshot    { get; init; }

    /// <summary>The policy could not be built, so a null <see cref="PolicySnapshot"/> does not mean the run
    /// has none: what it would have decided is unknown.</summary>
    public bool                 PolicyUnavailable { get; init; }

    /// <summary>Launched fresh by this daemon process, so every permission it raised passed through this
    /// daemon's bridges; never for a resume or an adopted agent, whose earlier refusals this process never saw.</summary>
    public bool                 BridgedSinceStart { get; init; }

    /// <summary>The runtime transport this agent actually launched on, reported to the server on
    /// AgentRegistered so it can validate its launch decision. Each runtime owns its own transport
    /// (<see cref="IHostedAgentRuntime.RuntimeTransport"/>), so this reports the same value on initial
    /// registration and every reconnect re-registration (the same instance survives a reconnect).</summary>
    public string RuntimeTransport => Runtime.RuntimeTransport;

    /// <summary><see cref="IHostedAgentRuntime.ResumeTransport"/>: what the resume ledger records.</summary>
    public string ResumeTransport => Runtime.ResumeTransport;

    /// <summary>Single-flight teardown latch — a plain field (not a property) so
    /// <see cref="System.Threading.Interlocked.CompareExchange(ref int,int,int)"/> can gate it. Exactly
    /// one teardown runs even if the launch-catch and the read-loop's finally race.</summary>
    public int CleanupStarted;

    /// <summary><see cref="CleanupStarted"/> as a bool, through a
    /// <see cref="System.Threading.Volatile"/> read: teardown latches it outside every per-agent gate,
    /// so a plain field read is not guaranteed to observe it.</summary>
    public bool IsCleanupStarted => Volatile.Read(ref CleanupStarted) != 0;

    /// <summary>Single-flight guard for reporting a published ACP launch-window
    /// reap verdict to the server — claimed (0→1) by the FIRST path that reports it, via
    /// <see cref="System.Threading.Interlocked.CompareExchange(ref int,int,int)"/>, so dedupe is
    /// structural rather than dependent on today's call-site ordering. Set by
    /// <see cref="AgentOrchestrator.FinalizeAgentRunAsync"/>'s verdict arm; read (via a plain
    /// <see cref="System.Threading.Volatile"/> read, no claim) by
    /// <see cref="AgentOrchestrator.StopAgentCoreAsync"/> to suppress a racing stop's non-failure
    /// "Completed" transition once a verdict has already been reported — the factory's
    /// pre-registration reclassification has no <see cref="AgentInstance"/> to
    /// share it with (see that method's remarks) — but it is the canonical claim any future
    /// verdict-reporting call site for this agent must take before sending.</summary>
    public int LaunchFailureVerdictReported;

    /// <summary>The in-place resume's hold on its source lease while its readiness is judged off the lane. A stop takes and
    /// releases it before the server hears the agent is gone, or a relaunch on the source would find it still leased.
    /// Read and written under the ledger lock.</summary>
    public IAsyncDisposable? ReadinessLease;

    /// <summary>The child's exact start-identity captured ONCE at spawn (the
    /// <c>ProcessStartToken</c>). Teardown uses THIS stored token — never a freshly-recaptured one — so a
    /// pid recycled after the child exited can't be adopted and later killed. Null only when the pid was
    /// never capturable (a non-live/degenerate pid — nothing to track).</summary>
    public string? StartIdentity { get; set; }

    /// <summary>Temp MCP config path written for hosted PR reviews; deleted on cleanup.</summary>
    public string? McpConfigPath { get; set; }

    /// <summary>The per-reviewer LocalPermissionBridge token URL minted for an unattended review-flow
    /// launch (null otherwise). Revoked on cleanup so the auto-approve path dies with the reviewer.</summary>
    public string? ReviewerBridgeToken { get; init; }

    /// <summary>The context bridge minted for this launch: the URL is its revoke handle, the file the copy
    /// <c>kcap mcp context</c> reads. Both are retired on cleanup.</summary>
    public ContextBridge? ContextBridge { get; init; }

    /// <summary>The reserved context server this launch was given; its <c>ServerId</c> is the one approval matches.</summary>
    public ContextServerLaunch? ContextServer { get; init; }

    public AgentPostureState Posture { get; init; } = new();

    /// <summary>Launched into a group chat: with the context tools or a shared workspace. Not a posture: every ledger entry
    /// records one, so a resumed solo agent carries it too.</summary>
    public bool InGroup { get; init; }

    /// <summary>
    /// Reason string sent to the server when ending the AgentSession. Defaults to
    /// "agent_exited" (claude exited on its own); HandleStopAgent flips it to
    /// "agent_stopped" so a user-initiated stop is still attributed correctly even
    /// if HandleStopAgent's own EndAgentSessionAsync call fails and the read-loop's
    /// finally-block call is the only one that lands.
    /// </summary>
    public string PendingEndReason { get; set; } = "agent_exited";

    /// <summary>Why this daemon stopped the agent, for a flow driver only: a person's stop
    /// (<c>agent_stopped</c>) or one the daemon made itself. Kept apart from <see cref="PendingEndReason"/>,
    /// which a park acknowledgement can reset; the session's end reason is unchanged.</summary>
    public string? StopDetail { get; set; }

    /// <summary>True while a park ack is outstanding; a sweep skips an agent already parking; reset
    /// on ambiguous ack to allow retry.</summary>
    public bool ParkAttemptInFlight { get; set; }

    // ── Local terminal attach ──────────────────────────────────
    // Internal: these expose the daemon-internal ITerminalSink, so they can't be public
    // on this public record (CS0053). They're only touched inside the daemon assembly.
    /// <summary>Local-terminal clients attached over the control socket.</summary>
    internal List<ITerminalSink> LocalSinks { get; } = [];
    internal Lock                SinksLock  { get; } = new();
    /// <summary>Each attached local client's last-reported size, for the resize min-clamp.</summary>
    internal Dictionary<ITerminalSink, Dim> ClientDims { get; } = [];
    public readonly record struct Dim(ushort Cols, ushort Rows);

    volatile CloudTerminalSink? _cloudSink;

    /// <summary>The cloud mirror's sink while the read loop runs; null for a private agent. Kept
    /// out of <see cref="LocalSinks"/>, which feeds the local dims clamp.</summary>
    internal CloudTerminalSink? CloudSink { get => _cloudSink; set => _cloudSink = value; }

    /// <summary>The server-aggregated min size across all web viewers (one value per agent,
    /// computed server-side from per-connection web dims), folded into the same min-clamp as the
    /// local clients so a small web viewer and a large local terminal share the one PTY at the
    /// smallest size — tmux semantics across surfaces. <c>null</c> when no web viewer is
    /// attached, so the clamp grows back to the local-only size. Guarded by <see cref="SinksLock"/>.</summary>
    internal Dim? WebDims { get; set; }

    /// <summary>Tripped when the agent terminates so an attached local client blocked on stdin wakes
    /// and flushes its final output, and transcript discovery stops before terminal status events are sent.</summary>
    internal CancellationTokenSource ExitedCts { get; } = new();

    internal Task? DiscoveryTask { get; set; }

    /// <summary>The run start a launch refused for its connection still owes. Finalization waits for it, so the run's
    /// stop cannot be followed by its start.</summary>
    internal Task? RunStartTask { get; set; }

    /// <summary>
    /// True for locally-launched agents: the orchestrator makes no per-agent server call
    /// and does not attach the SignalR sink. An explicit share clears this.
    /// </summary>
    public bool IsPrivate { get; init; }

    /// <summary>Set when the server refused this agent's registration: it holds no live entry under the id, and a
    /// status sent for it could overwrite the failure it recorded. The agent keeps running with nothing sent.</summary>
    public bool RegistrationRefused { get; private set; }

    readonly TaskCompletionSource<bool> _registration = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The server's first answer about the agent: true once it holds the agent, false once it refused it.
    /// A refusal about the reporting connection answers nothing, so the answer waits for the next registration.</summary>
    public Task<bool> Registration => _registration.Task;

    /// <summary>The reason the server gave for the first refusal of this agent's registration.</summary>
    public string? RegistrationRefusal { get; private set; }

    public void AcceptRegistration() => _registration.TrySetResult(true);

    public void RefuseRegistration(string? reason) {
        RegistrationRefusal ??= reason ?? "";
        RegistrationRefused =   true;
        _registration.TrySetResult(false);
    }

    /// <summary>No per-agent server call applies: a private agent, or one whose registration was refused.</summary>
    public bool IsServerSilent => IsPrivate || RegistrationRefused;

    /// <summary>Owned worktree (daemon-created — safe to remove on cleanup) vs borrowed cwd
    /// (the user's own checkout — never removed).</summary>
    public WorkLocation Work { get; init; } = WorkLocation.OwnedWorktree;

    /// <summary>Runs in an empty scratch workspace: its path is no repository, and teardown deletes it.</summary>
    public bool ScratchWorkspace { get; init; }

    /// <summary>Authorized live checkout mirrored into this owned worktree for a runtime that
    /// cannot safely execute in-place. Refreshed before each later review round.</summary>
    public string? BorrowedSnapshotSource { get; init; }

    AgentCheckout? _checkout;
    /// <summary>Where the work lives, as the status wire reports it. Resolved once: it reads
    /// .git entries, and neither the worktree nor the work location changes after launch.</summary>
    public AgentCheckout Checkout => _checkout ??= AgentCheckout.Resolve(Worktree, Work, BorrowedSnapshotSource);

    /// <summary>The per-agent delivery section, held across the whole of
    /// <see cref="AgentOrchestrator.DeliverInputAsync"/> for every vendor.
    /// <para>The reaper's validate-and-claim (<see cref="AgentOrchestrator.TryClaimReapAsync"/>) runs
    /// inside it, so a delivery and an activity-fenced (idle or wedge) claim are mutually exclusive:
    /// whichever lands first wins. Selection reads a snapshot and can never be the decision. An
    /// absolute-lifetime claim that cannot get the section within <c>ReapClaimGateWait</c> claims without
    /// it, so a delivery that never finishes cannot keep terminate out of reach.</para>
    /// <para>A delivery can block forever (a PTY <c>write(2)</c> to a child that stopped reading), so a
    /// waiter whose own action is needed to unblock the holder, like the graceful-stop wait in
    /// <see cref="AgentOrchestrator.StopAgentCoreAsync"/>, must bound its wait.</para>
    /// <para>Lock order: per-agent → clock and ordering → clock, never per-agent →
    /// <c>_statusReportOrderingGate</c>, which is held across a hub send.</para>
    /// <para>Never disposed: a parked reap claim or delivery would throw on a task nobody observes.</para></summary>
    public SemaphoreSlim BorrowedSnapshotGate { get; } = new(1, 1);

    /// <summary>0/1 single-flight latch claimed by the reaper that WON this agent, via
    /// <see cref="System.Threading.Interlocked.CompareExchange(ref int,int,int)"/> — the same shape as
    /// <see cref="CleanupStarted"/>, and interlocked rather than gate-guarded ON PURPOSE: the absolute-
    /// lifetime reap must be able to claim WITHOUT <see cref="BorrowedSnapshotGate"/> when a parked
    /// delivery is holding it (see <see cref="AgentOrchestrator.TryClaimReapAsync"/>), so the two claim
    /// paths cannot share a lock and must share a CAS instead.
    ///
    /// <para>Read via <see cref="IsReapClaimed"/> by <see cref="AgentOrchestrator.DeliverInputAsync"/>,
    /// which refuses to deliver to a condemned agent. Effectively write-once: a claimed agent is on its
    /// way down, and <see cref="AgentOrchestrator.StopAgentCoreAsync"/> flipping the status to
    /// "Completed" already takes it out of the reap candidate set permanently, so the latch adds no new
    /// terminality — it only makes the losing side of the race observable to the delivery path BEFORE
    /// teardown has physically closed the transport.</para>
    ///
    /// <para>The SOLE reset is <see cref="AgentOrchestrator.ParkReviewerAsync"/> on a
    /// <see cref="ParkAck.Ambiguous"/> ack: a park that got no definite reply tears down NOTHING, so it
    /// must un-condemn the still-Running agent (release the latch) for a later sweep to re-claim — a
    /// claim that neither parks nor reaps may not permanently strand a live reviewer. That reset runs
    /// while the agent is still Running (no teardown began) and before the in-flight guard is cleared,
    /// so it never races a path that already assumed terminality.</para></summary>
    public int ReapClaimed;

    /// <summary><see cref="ReapClaimed"/> as a bool, through a
    /// <see cref="System.Threading.Volatile"/> read — the un-gated absolute-lifetime claim
    /// path writes it outside any lock, so a plain field read is not guaranteed to observe it.</summary>
    public bool IsReapClaimed => Volatile.Read(ref ReapClaimed) != 0;

    /// <summary>Current PTY dimensions — the single source of truth for every dims send
    /// (registration, reconnect). Updated by every resize path (local clamp + web resize).
    /// Hosted agents initialise these to the fixed HostedPtyCols/Rows; ushort read/write is
    /// atomic, and stale-by-one-resize is harmless for best-effort dims.</summary>
    public ushort CurrentCols { get; set; }
    public ushort CurrentRows { get; set; }

    /// <summary>
    /// The live ACP transcript forwarder for this agent, set once
    /// <see cref="AgentOrchestrator.HandleLaunchAgent"/>'s post-registration bind
    /// (<c>AcpSessionStarted</c>) succeeds and the forwarder is constructed. <see langword="null"/>
    /// for every PTY agent (claude/codex — <see cref="HostedRuntimeStart.Transcript"/> is null for
    /// them) and for an ACP agent whose initial bind failed (nothing to drain in that case — see
    /// <see cref="AgentOrchestrator.StartAcpForwardingAsync"/>). Read by
    /// <see cref="AgentOrchestrator.FinalizeAgentRunAsync"/> to run the bounded final-drain before
    /// ending the session.
    /// </summary>
    public AcpForwarderHandle? AcpForwarder { get; set; }

    int _transcriptBind;

    /// <summary>Whether the server holds this agent's ACP transcript session: null while the bind is
    /// still in flight, false when it failed or was refused, or the agent records nothing.</summary>
    public bool? TranscriptBound {
        get => Volatile.Read(ref _transcriptBind) switch { 1 => true, 2 => false, _ => null };
        set => Volatile.Write(ref _transcriptBind, value switch { true => 1, false => 2, null => 0 });
    }

    /// <summary>
    /// Per-agent/per-setup <see cref="CancellationTokenSource"/>, linked to the daemon's shutdown
    /// token, created in <see cref="AgentOrchestrator.HandleLaunchAgent"/> BEFORE the fire-and-forget
    /// <see cref="AgentOrchestrator.StartAcpForwardingAsync"/> call — so it exists immediately,
    /// independent of whether the bind ever resolves. Both the bind/setup task and (once started) the
    /// forwarder's run task use ITS token rather than the raw daemon-wide shutdown token, so
    /// <see cref="AgentOrchestrator.FinalizeAgentRunAsync"/> can cancel just this agent's ACP work
    /// (on drain-timeout, and unconditionally at finalize) without touching any other agent or the
    /// daemon's own shutdown gate. <see langword="null"/> for every PTY agent (claude/codex) and set
    /// exactly once, at launch, for every ACP-capable runtime — never re-created for the same agent.
    /// </summary>
    public CancellationTokenSource? AcpCts { get; set; }
}

/// <summary>
/// Pairs a started <see cref="AcpTranscriptForwarder"/> with its fire-and-forget run task
/// (<see cref="AgentOrchestrator.ForwardAcpTranscriptAsync"/>'s return
/// value) so <see cref="AgentOrchestrator.FinalizeAgentRunAsync"/> can await the SAME task (bounded)
/// at teardown without re-deriving or re-wrapping it.
/// </summary>
internal sealed record AcpForwarderHandle(AcpTranscriptForwarder Forwarder, Task RunTask);

/// <summary>Ring buffer that keeps the last 2 MB of terminal output.</summary>
public class TerminalOutputBuffer {
    readonly List<byte[]> _chunks = [];
    int                   _totalBytes;
    public const int      MaxBytes = 2 * 1024 * 1024;

    public void Append(byte[] data) {
        lock (_chunks) {
            _chunks.Add(data);
            _totalBytes += data.Length;

            while (_totalBytes > MaxBytes && _chunks.Count > 1) {
                _totalBytes -= _chunks[0].Length;
                _chunks.RemoveAt(0);
            }
        }
    }

    public List<byte[]> GetAll() {
        lock (_chunks) { return [.._chunks]; }
    }

    /// <summary>Flattens the retained ring into one buffer for a one-time replay to a
    /// newly-attached client (bounded by <see cref="MaxBytes"/>).</summary>
    public byte[] Snapshot() {
        lock (_chunks) {
            var ms = new MemoryStream(_totalBytes);
            foreach (var c in _chunks) ms.Write(c);

            return ms.ToArray();
        }
    }
}

internal partial class AgentOrchestrator : IAsyncDisposable, IHostAgentWorktrees {
    readonly ConcurrentDictionary<string, AgentInstance>       _agents = new();

    // The change-generation counter behind the DaemonStatus push. Optional ctor param so the
    // existing direct-construction sites (and DI, which resolves an optional parameter to a
    // registered singleton when one exists) keep compiling unchanged.
    readonly DaemonStatusNotifier _statusNotifier;

    // One timer for every hosted agent's subagent expiry. RescheduleSubagentExpiry is the only code
    // that touches it, always under this lock, which DisposeAsync also takes: a callback entered
    // after disposal returns before it can publish or re-arm.
    readonly Lock   _subagentExpiryLock = new();
    readonly ITimer _subagentExpiry;
    bool            _subagentExpiryDisposed;

    // One timer for the silence wait. Same discipline as subagent expiry: the callback and
    // DisposeAsync share this lock, and a callback that entered after disposal returns first.
    readonly Lock   _quietTurnLock = new();
    readonly ITimer _quietTurn;
    bool            _quietTurnDisposed;

    /// <summary>Test seam: runs under <see cref="_subagentExpiryLock"/> after the disposal check and
    /// before the sweep, so a test can move the clock between a call's admission and its visit to
    /// each agent's clock.</summary>
    internal Action? BeforeSubagentSweepForTest { get; set; }

    /// <summary>A live report is "alive now"; one stamped further behind the daemon's wall clock
    /// than this says nothing and is dropped before it reaches a clock. The bridge runs its handlers
    /// independently, so a report admitted early can be processed late — this is what keeps a live
    /// report held across its own stop dead however long it was held. Stops are facts and are never
    /// aged out.</summary>
    internal static readonly TimeSpan SubagentLiveReportFreshness = TimeSpan.FromSeconds(60);

    readonly PolicySnapshotProvider? _policySnapshots;

    /// <summary>
    /// Relays a borrowed reviewer's flow submission to the server under the DAEMON's credential.
    ///
    /// <para>The daemon runs unsandboxed with the real HOME, so its token store resolves; the
    /// reviewer's does not. <paramref name="apiPath"/> comes from the bridge's own fixed route table,
    /// never from the request, so a sandboxed child cannot steer this at an arbitrary API path.</para>
    /// </summary>
    async Task<(int Status, string Body)> ForwardFlowSubmissionAsync(
            string apiPath, string body, CancellationToken ct) {
        using var http = await _http.ForBackgroundAsync(ct);
        using var content  = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(
            $"{_config.ServerUrl.TrimEnd('/')}{apiPath}", content, ct);

        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>Test seam: exposes which notifier this orchestrator actually pulses into, so a DI
    /// wiring test can pin that the registered singleton — not a private fallback nobody
    /// subscribes to — is the one every agent mutation reaches (see DaemonStatusWiringTests).</summary>
    internal DaemonStatusNotifier StatusNotifierForTest => _statusNotifier;

    int _discoveryStarts;
    internal int DiscoveryStartsForTest => Volatile.Read(ref _discoveryStarts);

    int _codexProbesArmed;
    internal int CodexProbesArmedForTest => Volatile.Read(ref _codexProbesArmed);

    // Durable PID records + this daemon's logical identity/epoch for
    // crash-survivor reaping. Initialized in the ctor from config.
    readonly AgentPidRecordStore? _pidRecords;
    readonly AgentKillQuarantine? _quarantine;
    readonly OrphanReaper?        _orphanReaper;

    // Tail-of-PTY capture for a FAILED launch, under the same per-daemon record root as the PID
    // records ({state}/{name}/agents/failed/) — survives worktree teardown for post-mortem.
    readonly FailedLaunchLog?     _failedLaunchLog;
    readonly HandoffOutcomeStore  _handoffOutcomes;
    readonly string               _daemonId    = "";
    readonly string               _daemonEpoch = "";

    // The durable positive-death-evidence outbox.
    // Fed at every CONFIRMED-gone seam — the OrphanReaper record pass, the quarantine drain,
    // and the StopAgent-fallback reap — always ledger-append BEFORE source-delete so
    // a crash between the two re-derives from the leftover source and Upsert (idempotent on the
    // source-stable (AgentId, OldEpoch) key) collapses onto the committed entry. Lives in the same
    // state dir as _pidRecords, under the same atomic temp+rename discipline.
    readonly ResolvedCandidatesLedger? _resolvedLedger;

    // The durable marker-candidate source store for a
    // RECORDLESS prior-epoch survivor. The env-marker scan persists a source BEFORE the kill and
    // resolves it through the (a)/(b)/(c) matrix; on confirmed death it emits into _resolvedLedger with a
    // NULL flow (the env is untrusted) unless a co-existing durable RECORD supplies a trusted flow.
    readonly MarkerCandidateStore? _markerCandidates;

    // The per-daemon record root ("{stateDir}/{name}") every durable per-daemon store shares.
    // Retained so the next-boot handoff can be exercised over the same root a restarted daemon would use.
    readonly string _pidRecordRoot;

    readonly AttachmentStore _attachmentStore;
    readonly AttachmentFetcher _attachmentFetcher;

    // The durable coverage boot-chain verdict,
    // folded in DaemonRunner (before Connect) and stashed on config. Advertised on the enriched
    // DaemonConnect payload; a Linux/macOS value is inert (the server consumes it only on Windows).
    readonly bool        _recordlessSurvivorsImpossible;

    // The epoch-scoped sequenced-command handler.
    // Owns the contiguous-prefix watermark + the daemon's single server-command execution lane; injected
    // with this orchestrator's ReadLiveness / stop-admission probe / the server's CommandAck +
    // CommandRejected sends so it stays unit-testable without a live hub.
    //
    // Un-sequenced launches and stops do not bypass it — they are
    // committed onto the SAME serial lane via SubmitUnsequenced, so cross-format arrival order holds by
    // construction and nothing is ever refused for its FORMAT (the server mixes formats permanently by
    // design: the sequenced tuple rides only the review-flow settlement lane, while ordinary launches and
    // every stop are un-sequenced). NOT readonly, because publication is a guarded transition rather than
    // a plain field write (see PublishSequencedProcessor) — but still single-assignment for the process
    // lifetime, since the daemon epoch is a per-boot GUID pinned before services are built: exactly one
    // null->live transition, never a replacement or reset. Read through Processor.
    SequencedCommandProcessor? _processor;

    // Transition barrier ("no dual domain, ever"). ONE orchestrator-owned lock shared by un-sequenced
    // handler admission and processor publication: a handler takes it to snapshot _processor and, on null,
    // RESERVES the inline slot before invoking the core; publication takes the same lock to install the
    // processor and capture that reservation, which the lane awaits before executing its first item.
    // Snapshot+reserve is therefore atomic with publication — a handler that saw null cannot start inline
    // work after the lane has begun, and the lane cannot begin while a reserved inline item exists.
    // In production the null window does not exist at all (publication happens in this constructor, before
    // any handler is wired), so the barrier is defence-in-depth; the deferred-publication test seam is
    // what makes it observable.
    readonly object _domainLock = new();
    int _inlineInFlight;
    TaskCompletionSource? _inlineDrained;

    // The un-sequenced payload CLASSES. The legacy StopAgent hub method carries only an agent id, so
    // its payload key is a constant and every un-sequenced stop for one target coalesces onto one queued
    // entry per launch segment. Launches never coalesce (two launches for one id are two distinct
    // instances), so their key is a fixed placeholder the processor ignores for that kind.
    const string UnsequencedStopPayloadKey   = "stop";
    // Apart from "stop", so neither kind of stop is coalesced into the other.
    const string UnsequencedKeepingStopPayloadKey = "stop-keeping-session";
    const string UnsequencedLaunchPayloadKey = "launch";

    // The only thing a caller can say when the lane has stopped accepting. There is no reply surface
    // for an un-sequenced stop, so this covers launches only.
    const string ShutdownRefusedLaunchReason =
        "daemon_shutting_down: the daemon is tearing down and did not start this launch";

    // Single-flight latches so a slow sweep (each survivor consumes a
    // ~5s TERM grace sequentially) can't overlap itself when the next heartbeat tick fires — otherwise
    // sweeps accumulate, double-signal, and re-scan /proc concurrently. A tick whose prior sweep is still
    // running is simply skipped. 0 = idle, 1 = running (Interlocked-gated).
    int _orphanSweepRunning;
    int _quarantineSweepRunning;
    readonly DaemonConfig                                      _config;
    readonly ConfigRoot                                        _configRoot;
    // The vendors this daemon sees, resolved once for its lifetime: an override cannot change under
    // a running process, and the inventory refresh would otherwise re-resolve all nine per TTL.
    readonly HarnessRegistry                                   _harnesses;
    readonly ServerConnection                                  _server;
    readonly WorktreeManager                                   _worktreeManager;
    readonly RepoMatcher                                       _repoMatcher;
    readonly IPtyProcessFactory                                _ptyFactory;
    readonly ICapacitorHttpClient                              _http;
    readonly TokenStore                                        _tokens;
    readonly LocalPermissionBridge                             _permissionBridge;
    readonly PermissionPromptBroker                            _permissionBroker;
    readonly IReadOnlyDictionary<string, IHostedAgentLauncher> _launchers;
    readonly IReadOnlyDictionary<string, IHostedAgentRuntimeFactory> _runtimeFactories;
    readonly TimeProvider                                      _time;
    readonly ILogger<AgentOrchestrator>                        _logger;

    /// <summary>Serialises + coalesces the background capability refresh fired after a certification
    /// rejection. See SingleFlightRefresh for why bare fire-and-forget was unsafe here.</summary>
    readonly SingleFlightRefresh _capabilityRefresh = new();
    int                          _republishRequested;
    int                          _catalogProbeRequested;
    // Vendors whose catalog alone a pass must re-probe; sticky for the same reason as the flags.
    readonly ConcurrentDictionary<string, byte> _catalogRetries = new(StringComparer.Ordinal);
    int                          _rediscoveryRequested;
    bool                         _discoveryPublicationPending;
    bool                         _unattendedClassificationPending;

    // Hosted-agent PTYs are spawned at a fixed size and never resized. The daemon
    // reports these dims to the server right after the agent registers (and on
    // reconnect) so the read-only viewers (web/desktop xterm) lock to exactly the
    // width Claude drew for — otherwise the viewer auto-fits its panel and the
    // mismatched columns garble the TUI. PtyDefaults is the single source
    // of truth, shared with IPtyProcessFactory.Spawn's defaults so they can't drift.
    const ushort HostedPtyCols = PtyDefaults.Cols;
    const ushort HostedPtyRows = PtyDefaults.Rows;

    /// <summary>The per-agent heartbeat/reap sweep period. Named rather than inlined because
    /// <see cref="ReapClaimGateWait"/> is sized against it — that relation is asserted by a test, so a
    /// change here cannot silently weaken the one-claim-waiter-per-agent property.</summary>
    internal static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);

    readonly PeriodicTimer _heartbeatTimer;

    // heartbeat tightened from 60 s SendAsync to round-trip Ping.
    // tick halved (15 → 7 s) and deadline halved (10 → 5 s) so a
    // displaced-slot mismatch or a hung transport is caught within ~10 s
    // instead of ~25 s. This is independent of SignalR's transport timeout
    // (which stays at the 30 s default) — the heartbeat is the daemon's
    // application-level liveness probe.
    readonly PeriodicTimer _daemonHeartbeat;

    static readonly TimeSpan PingDeadline = TimeSpan.FromSeconds(5);

    // proactively refresh the active profile's auth token ahead of expiry so a
    // continuously-running daemon keeps a WorkOS sliding-inactivity session alive (up to its
    // absolute lifetime) rather than forcing a `kcap login` after an idle period. The tick is
    // cheap (a token-file read + expiry compare) and only calls the refresh endpoint when the
    // token is within ProactiveRefreshWindow of expiry; TokenRefreshLoop further rate-limits
    // attempts to at most one per ProactiveRefreshMinInterval, so refresh traffic stays bounded
    // even for a failing refresh or a short-lived token that keeps re-entering the window.
    readonly PeriodicTimer _tokenRefresh;

    // Periodic sweep of the cross-vendor lifecycle + transcript spools. Covers
    // backlogs left behind by vendors whose session-end never fires another `kcap` hook process
    // (Kiro/OpenCode watcher-owned session-end, Antigravity/Codex-desktop GUI idle/parent-exit) —
    // see SpoolDrainLoop's doc comment. 60s mirrors the reaper-style cadence of the other timers;
    // the drain's own per-tick budget keeps a slow/unreachable server from stalling the daemon.
    readonly PeriodicTimer _spoolDrain;

    // Title resolution ladder (native transcript title → server title → one local generation).
    // 60s: a title is display convenience — the lanes it drives are either cheap (a transcript
    // scan) or explicitly rate-limited by TitleResolveLoop itself.
    readonly PeriodicTimer _titleResolve;

    ITitleServerPort _titleServer;
    internal ITitleServerPort TitleServerForTest { set => _titleServer = value; }

    /// Null until <see cref="RunTitleResolveLoopAsync"/> builds it.
    volatile TitleResolveLoop? _titleLoop;

    // Refresh once the token is within this much of its expiry. Kept above the 60 s tick plus the
    // reactive 30 s IsExpired margin, so proactive refresh still fires before a hook would hit the
    // margin — but no wider, so a token minted seconds ago at login isn't refreshed on the spot.
    static readonly TimeSpan ProactiveRefreshWindow = TimeSpan.FromMinutes(2);

    // Hit the refresh endpoint at most once per this interval (see TokenRefreshLoop). Small
    // enough that a healthy token issued with a short lifetime is still renewed before it
    // lapses during idle; large enough that a dead/rotated refresh token isn't re-hit every
    // tick.
    static readonly TimeSpan ProactiveRefreshMinInterval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long <see cref="FinalizeAgentRunAsync"/> waits on the (reconnect-retrying)
    /// EndAgentSession call before proceeding with local cleanup regardless. Covers a
    /// typical transient SignalR blip with margin; a longer outage proceeds to cleanup
    /// while the retry continues in the background. Settable so tests don't wait 30s.
    /// </summary>
    internal TimeSpan EndAgentSessionBudget { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long an exited agent's end waits for its transcript's final drain. As long as the server gives a
    /// watcher it has told to stop, so a hung send can hold up neither the end nor the teardown.</summary>
    internal TimeSpan RecordingDrainBudget { get; set; } = TimeSpan.FromSeconds(10);

    // Linked to IHostApplicationLifetime.ApplicationStopping so the shutdown gate
    // trips as soon as the host begins stopping — the same instant ServerConnection's
    // _ct (also ApplicationStopping) cancels SignalR calls. Otherwise there's a
    // window between ApplicationStopping firing and DisposeAsync running where
    // server calls would still throw TaskCanceledException unguarded.
    readonly CancellationTokenSource _shutdownCts;
    readonly AdmissionFence _admission;
    readonly LaunchConsentGate _consentGate;

    // Keyed by the sink, not the agent: a sink is tracked until its own stop returns, which can be
    // after its agent left _agents.
    readonly Lock                       _cloudSinksLock = new();
    readonly HashSet<CloudTerminalSink> _cloudSinks     = [];
    bool                                _cloudSinksClosed;

    internal CloudTerminalSinkOptions CloudSinkOptions { get; set; } = new();

    /// <summary>Null for a private agent, and once shutdown has closed the registry. Constructing
    /// the sink starts its pump, so admission under the lock leaves no untracked pump and no
    /// tracked sink that has not started.</summary>
    internal CloudTerminalSink? TryStartCloudSink(AgentInstance agent) {
        if (agent.IsServerSilent) return null;

        lock (_cloudSinksLock) {
            if (_cloudSinksClosed) return null;

            var sink = new CloudTerminalSink(
                agent.Id, agent.SinksLock, agent.OutputBuffer,
                _server.SendTerminalOutputAsync,
                _server.SendTerminalDimensionsAsync,
                () => _server.IsReady,
                _logger, _time, CloudSinkOptions, _shutdownCts.Token);

            _cloudSinks.Add(sink);

            return sink;
        }
    }

    /// <summary>Guards <see cref="DisposeAsync"/> so its body runs exactly once — the DI
    /// container tracks this singleton AND <c>DaemonRunner</c> disposes it explicitly, so
    /// DisposeAsync runs twice by construction on every shutdown. Without the guard, disposing
    /// <see cref="_shutdownCts"/> would make the second pass throw ObjectDisposedException into
    /// DI teardown (NativeAOT: unhandled → abort()).</summary>
    int _disposeOnce;

    /// <summary>Counts entries into the <see cref="DisposeAsync"/> body (post-guard). Test seam:
    /// proves durably that a second dispose did NOT re-enter the body.</summary>
    int _disposeBodyRuns;

    internal int DisposeBodyRuns => Volatile.Read(ref _disposeBodyRuns);

    /// <summary>Test seam: the shutdown CTS, so tests can assert it ends cancelled AND disposed
    /// after the first dispose pass (removal of the Dispose call fails the suite).</summary>
    internal CancellationTokenSource ShutdownCtsForTests => _shutdownCts;

    public AgentOrchestrator(
            DaemonConfig                                      config,
            ConfigRoot                                        configRoot,
            HarnessRegistry                                   harnesses,
            ServerConnection                                  server,
            WorktreeManager                                   worktreeManager,
            RepoMatcher                                       repoMatcher,
            IPtyProcessFactory                                ptyFactory,
            IHttpClientFactory                                httpClientFactory,
            ICapacitorHttpClient                              http,
            TokenStore                                       tokens,
            LocalPermissionBridge                             permissionBridge,
            IReadOnlyDictionary<string, IHostedAgentLauncher> launchers,
            IReadOnlyDictionary<string, IHostedAgentRuntimeFactory> runtimeFactories,
            IHostApplicationLifetime                          lifetime,
            ILogger<AgentOrchestrator>                        logger,
            LaunchConsentGate                                 consentGate,
            TimeProvider                                      time,
            // Test-only: leave the sequenced processor unpublished so a test can drive the
            // pre-settlement inline arm and the publication barrier explicitly (see
            // PublishSequencedProcessorForTest). Production ALWAYS publishes here, before any handler is
            // wired, so the null window this exposes never exists in a running daemon.
            bool                                              deferProcessorPublication = false,
            // Null in every pre-existing construction site — those daemons just get a private
            // notifier nobody subscribes to. DaemonRunner passes the DI-registered singleton so a
            // StatusSubscribe waiter sees every mutation this orchestrator makes.
            DaemonStatusNotifier?                             statusNotifier = null,
            // Null in every pre-existing construction site — those get a private broker nobody else
            // reaches. DaemonRunner passes the DI-registered singleton so the permission bridge and
            // local IPC attribute against the same pending-request set this orchestrator withdraws from.
            PermissionPromptBroker?                           permissionBroker = null,
            // Null in every pre-existing construction site — those launches carry no policy snapshot
            // at all. DaemonRunner's bare AddSingleton lets DI fill this in production.
            PolicySnapshotProvider?                           policySnapshots = null,
            // Null outside DaemonRunner: a private fence over this daemon's own marker path. DaemonRunner
            // passes the singleton the control socket fences.
            AdmissionFence?                                   admissionFence = null,
            // Null outside DaemonRunner: no accounts, so no catalog is probed per account.
            AccountsPublisher?                                accounts = null,
            // Null outside DaemonRunner: limit hits seen on screen are not recorded.
            AccountReadingSink?                               readings = null,
            // Null outside DaemonRunner: hosted sessions stay on their watchers.
            DaemonRecorder?                                   recorder = null,
            // Null outside DaemonRunner: no session is steered through the mod.
            ModAttachments?                                   attachments = null,
            // Null outside DaemonRunner: a private store over this daemon's own state directory.
            SharedWorkspaceHolds?                             sharedWorkspaceHolds = null
        ) {
        SharedWorkspaceHolds = sharedWorkspaceHolds ?? new SharedWorkspaceHolds(config.Store.StateDirectory(config.Name), time);
        SharedWorkspaces     = new SharedWorkspaceCommands(SharedWorkspaceHolds, this, worktreeManager, logger);
        Postures             = new SetAgentPostureHandler(id => _agents.GetValueOrDefault(id), RecordPosture, PostureEnforcementOf);
        _recorder        = recorder;
        _attachments     = attachments;
        if (attachments is not null) attachments.Hosts = Hosts;
        AccountsSnapshot = accounts is null ? static () => null : () => accounts.Current;
        _readings        = readings;
        _admission = admissionFence ?? new AdmissionFence(
            config.Store.RetiringMarkerPath(config.Name), config.InstanceId, time,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AdmissionFence>.Instance);
        _shutdownCts       = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        _time              = time;
        _dispatchedInputs  = new(time);
        _heartbeatTimer    = new(HeartbeatInterval, time);
        _daemonHeartbeat   = new(TimeSpan.FromSeconds(7), time);
        _tokenRefresh      = new(TimeSpan.FromSeconds(60), time);
        _spoolDrain        = new(TimeSpan.FromSeconds(60), time);
        _titleResolve      = new(TimeSpan.FromSeconds(60), time);
        _config            = config;
        _unattendedClassificationPending = config.StartupUnattendedClassificationPending;
        _configRoot        = configRoot;
        _tokens            = tokens;
        _harnesses         = harnesses;
        _server            = server;
        _server.OnCredentialResolved = ObserveCredential;
        _server.EndsNoSession        = RanDisabledSession;
        _server.IsDisabledByPerson   = IsDisabled;
        _worktreeManager   = worktreeManager;
        _repoMatcher       = repoMatcher;
        _ptyFactory        = ptyFactory;
        _http              = http;
        _titleServer       = new TitleServerPort(http, config.ServerUrl);
        _permissionBridge  = permissionBridge;
        _permissionBroker  = permissionBroker ?? new();
        _launchers         = launchers;
        _runtimeFactories  = runtimeFactories;
        _logger            = logger;
        _consentGate       = consentGate;
        RequestSessionWatcherStop = (key, agentId) => {
            var watchers = WatcherPaths.FromEnvironment(config.ConfigRoot);
            WatcherStop.MarkKept(watchers, key, agentId);
            WatcherStop.Request(watchers, key, time);
        };
        _statusNotifier    = statusNotifier ?? new();
        if (accounts is not null) accounts.Changed += OnAccountsChanged;
        _subagentExpiry    = _time.CreateTimer(
            _ => RescheduleSubagentExpiry(announce: false), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _quietTurn = _time.CreateTimer(
            _ => RescheduleQuietTurn(), null, AgentActivityClock.QuietTurn, Timeout.InfiniteTimeSpan);
        _policySnapshots   = policySnapshots;

        // Per-daemon PID-record store + this daemon's logical id + boot epoch.
        // Records live under "{stateDir}/{name}/agents" so they are unambiguously THIS daemon's own
        // (the startup reap only touches its own leftovers). DaemonId is a stable per-name identity;
        // DaemonEpoch is fresh per boot so the env-marker scan can tell a prior incarnation's
        // survivors from the current incarnation's live children.
        var recordRoot = config.Store.StateDirectory(config.Name);
        _pidRecordRoot = recordRoot;
        _attachmentStore = new AttachmentStore(recordRoot);
        _attachmentFetcher = new AttachmentFetcher(
            httpClientFactory, _server.Credentials, logger);
        _pidRecords  = new AgentPidRecordStore(recordRoot, logger);
        ResumeLedger      = ResumeLedgerStore.For(config.Store, config.Name, time);
        ParticipantLedger = ResumeLedgerStore.ParticipantsFor(config.Store, config.Name, time);
        _failedLaunchLog = new FailedLaunchLog(recordRoot, time);
        _handoffOutcomes = new HandoffOutcomeStore(recordRoot, time);
        _quarantine  = new AgentKillQuarantine(logger, time);
        _daemonId    = ComputeDaemonId(config.Name);
        _daemonEpoch = config.DaemonEpoch ?? Guid.NewGuid().ToString("N");
        _recordlessSurvivorsImpossible = config.RecordlessSurvivorsImpossible;

        // The resolved-candidates ledger shares the PID
        // record root so all durable per-daemon state lives together. The OrphanReaper's record-pass
        // callback emits into it before the source delete; the drain and StopAgent
        // fallback below emit directly. All three are append-before-delete + idempotent.
        _resolvedLedger = new ResolvedCandidatesLedger(recordRoot, logger);
        // The marker-candidate source store
        // shares the same record root. A recordless survivor resolves with a NULL flow (env untrusted);
        // a co-existing durable record's TRUSTED flow is routed through onRecordResolved by EmitAndClear.
        _markerCandidates = new MarkerCandidateStore(recordRoot, logger);
        _orphanReaper = new OrphanReaper(_pidRecords, _daemonId, _daemonEpoch, logger, time,
            onRecordResolved: (a, e, fr, role) => {
                // The server clears the flow role this evidence names, and a participant resumed under its own
                // id still holds that role.
                var resuming = ParticipantResumes(a);
                _resolvedLedger?.Upsert(a, e, resuming ? null : fr, resuming ? null : role);
            },
            markerStore: _markerCandidates,
            onMarkerResolved: (a, e) => _resolvedLedger?.Upsert(a, e, null, null),
            stoppedForResume: a => (ResumeLedger?.TryRead(a) ?? ParticipantLedger?.TryRead(a))?.State == ResumeState.Resuming);

        // Publish the epoch-scoped processor
        // BEFORE any handler is wired, so no command can ever observe a null one in production.
        if (!deferProcessorPublication) PublishSequencedProcessor();

        // Wire up server commands
        _server.SendsShutdownNotice      = true;
        _server.OnLaunchAgent            += HandleLaunchAgent;
        // The un-sequenced legacy stop is committed onto the same serial lane
        // as everything else rather than executed inline on the pump. Internal reaping and local-socket
        // stops deliberately keep calling HandleStopAgent directly — routing them through the lane
        // would let a parked consent prompt delay reviewer reaping, the exact inversion of its purpose.
        _server.OnStopAgent              += HandleUnsequencedStopAgent;
        _server.OnStopAgentKeepingSession += HandleStopAgentKeepingSession;
        _server.OnSendInput              += HandleSendInput;
        _server.OnSendSpecialKey         += HandleSendSpecialKey;
        _server.OnSendRawInput           += HandleSendRawInput;
        _server.OnResizeTerminal         += HandleResizeTerminal;
        _server.OnCompactAgent           += HandleCompactAgent;
        _server.ReRegisterAgentsHook          =  ReRegisterAgentsAsync;
        // Acks and status reports sent inside the registration bracket are dropped by the IsReady gate,
        // so this report, and the ack redelivery it runs, is what reaches the server for that window.
        // Not awaited: a parked send must not hold up the reconnect path.
        _server.OnRegisteredHook              =  () => { _ = SendStatusReportNowAsync(); return Task.CompletedTask; };
        _server.FindRepoForRemoteHandler      =  HandleFindRepoForRemote;
        _server.HostedRuntimeFactories        =  _runtimeFactories;
        _server.ContextServerReady            =  ContextServerReady;
        _permissionBridge.AttributeHandler    =  HandleAttributePermission;
        _permissionBridge.InputWaitHandler    =  HandleInputWait;
        _permissionBridge.SubagentWorkHandler =  HandleSubagentWork;
        _permissionBridge.SessionStartHandler =  HandleSessionStart;
        _permissionBridge.ToolSettledHandler  =  HandleToolSettled;
        _permissionBridge.SubagentHandler     =  HandleSubagent;
        _server.ProbeBorrowSourceHandler      =  HandleProbeBorrowSource;
        // The side-effect-free reviewer-model preflight: pure resolution over the advertised
        // resolvers — no subprocess/worktree/config side effects.
        _server.ResolveReviewerModelHandler   =  req => Task.FromResult(HandleResolveReviewerModel(req));

        // The server prunes the resolved-candidates
        // ledger per-entry via AckResolvedCandidates (synchronous void handler); the connect payload
        // re-advertises the un-acked snapshot alongside the periodic DaemonStatusReport.
        _server.OnAckResolvedCandidates       += HandleAckResolvedCandidates;
        _server.GetResolvedStartupCandidates  =  () => [.. _resolvedLedger?.Snapshot() ?? []];
        // Advertise the ledger's monotonic high-water on
        // the connect payload (BuildStatusReport carries it on the periodic self-report) so the server
        // learns the generation frontier even after sparse acks prune entries.
        _server.GetHighestResolutionGeneration =  () => _resolvedLedger?.HighestResolutionGeneration;

        // Mirror the per-platform startup-completeness signals
        // into the DaemonConnect payload (the periodic DaemonStatusReport carries them via
        // BuildStatusReport). Additive/inert until the paired server PR consumes them; finalized
        // alongside the sequenced counters in a later task.
        _server.GetStartupReapComplete         =  ComputeStartupReapComplete;
        _server.GetUnresolvedStartupCandidates =  () => [.. _orphanReaper?.BlockedCandidates() ?? []];
        _server.GetStartupDiscovery            =  () => _orphanReaper?.CurrentDiscovery;

        // Route the sequenced-command receive seams and
        // mirror the watermark counters + kill-quarantine snapshot onto the connect payload. StopAgentV2
        // goes through the processor's serial lane; AckProcessedPrefix retires identity-cache entries;
        // RequestStatusReport is answered by an immediate out-of-band DaemonStatusReport.
        _server.OnStopAgentV2          += HandleStopAgentV2;
        _server.OnAckProcessedPrefix   += ack => _processor?.AckPrefix(ack);
        _server.OnRequestStatusReport  += () => SendDaemonStatusReportOnceAsync();
        _server.OnRequestStatusReport2 += SendDaemonStatusReportOnceAsync;
        _server.GetHighestAcceptedSeq  =  () => _processor?.HighestAcceptedSeq;
        _server.GetLastProcessedSeq    =  () => _processor?.LastProcessedSeq;
        _server.GetQuarantined         =  () => [.. QuarantineSnapshot()];
        // The DaemonConnect epoch reads THIS orchestrator's
        // per-boot _daemonEpoch (the same source the processor is scoped to), so the advertised epoch
        // can't diverge from it even if config.DaemonEpoch were left unpinned (tests).
        _server.GetDaemonEpoch         =  () => _daemonEpoch;

        _server.GetLiveAgentIds = LiveAgentIds;
        _server.GetRecoverySnapshot = TakeRecoverySnapshot;

        // Richer live-agent metadata (kind + flow identity) alongside the ids.
        _server.GetLiveAgents = () => [.. BuildLiveAgents()];
        _server.GetResumingAgents = ResumingClaims;
        _server.GetActiveCount = ActiveCountSnapshot;

        // Start heartbeat loops
        _ = RunHeartbeatLoopAsync(_shutdownCts.Token);
        _ = RunDaemonHeartbeatLoopAsync(_shutdownCts.Token);
        _ = RunTokenRefreshLoopAsync(_shutdownCts.Token);
        _ = RunSpoolDrainLoopAsync(_shutdownCts.Token);
        _ = RunTitleResolveLoopAsync(_shutdownCts.Token);
        _ = RunDaemonStatusReportLoopAsync(_shutdownCts.Token); // periodic self-report
    }

    /// <summary>The published processor, snapshotted under the transition lock so no command handler
    /// can act on a stale null (which for a sequenced command would fail it closed as a malformed tuple).</summary>
    SequencedCommandProcessor? Processor { get { lock (_domainLock) return _processor; } }

    /// <summary>Build and publish the sequenced processor. Runs exactly once — the daemon epoch is a
    /// per-boot GUID pinned before services are built, so this is a single null-&gt;live transition with no
    /// replacement or reset case. The start barrier is created BEFORE the processor (its lane awaits it),
    /// and completed only once any inline slot reserved by a handler that saw null has drained: that is
    /// what makes "the lane cannot begin while a reserved inline item exists" a mechanism rather than a
    /// claim.</summary>
    void PublishSequencedProcessor() {
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // ReadLiveness gives it the confirmed-death-precedence liveness read a duplicate CommandAck needs;
        // IsKnownStopTarget is the un-sequenced stop-admission probe; the two server sends are its
        // ack/reject channels.
        var processor = new SequencedCommandProcessor(
            _daemonEpoch, ReadLiveness, _server.CommandAckAsync, _server.CommandRejectedAsync, _logger, _time,
            isKnownStopTarget: IsKnownStopTarget, startBarrier: startGate.Task);

        Task? inlineDrained;
        lock (_domainLock) {
            _processor = processor;
            inlineDrained = _inlineDrained?.Task; // the reservation, if a null-snapshot handler is mid-flight
        }

        if (inlineDrained is null) { startGate.SetResult(); return; }

        _ = inlineDrained.ContinueWith(_ => startGate.TrySetResult(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Stop-admission probe: whether this id is a real un-sequenced stop target OUTSIDE the
    /// processor's own in-flight-launch set. Called INSIDE the processor's critical section, so it must stay
    /// cheap and non-blocking — a registry hit (lock-free) answers the overwhelmingly common case, and only
    /// a miss reaches the single existence check on the durable PID record.
    ///
    /// <para>The PID-record arm is load-bearing, not belt-and-braces: <see cref="HandleStopAgent"/> falls
    /// back to <see cref="TryStopByPidRecordAsync"/> for an id this incarnation never registered, which is
    /// how the server's registry-independent physical stop reaps a prior incarnation's survivor. Such a stop
    /// is NOT the no-op that justifies dropping unknown targets, so admission has to see it.</para>
    ///
    /// <para>A resume-ledger entry is a target for the same reason: the stop withdraws it.</para></summary>
    bool IsKnownStopTarget(string agentId) =>
        !string.IsNullOrEmpty(agentId)
     && (_agents.ContainsKey(agentId)
      || _keptSessions.ContainsKey(agentId)
      || _attachments?.Holds(agentId) == true
      || (_pidRecords?.Exists(agentId) ?? false)
      || _resumeCandidates.ContainsKey(agentId)
      || (StoreFor(agentId) is { } ledger && File.Exists(ledger.EntryPath(agentId))));

    /// <summary>Snapshot the processor and, when it is still null, RESERVE the inline slot in the SAME
    /// critical section publication uses. Returns null to mean "run inline, then call
    /// <see cref="ReleaseInlineSlot"/>" — the release is the caller's obligation in a <c>finally</c>.</summary>
    SequencedCommandProcessor? SnapshotProcessorReservingInlineSlot() {
        lock (_domainLock) {
            if (_processor is { } live) return live;

            _inlineInFlight++;
            _inlineDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return null;
        }
    }

    /// <summary>Release a reserved inline slot. Counted, so concurrent inline handlers (the pump
    /// serializes them today, but nothing here depends on that) all have to finish before the lane's first
    /// item may run.</summary>
    void ReleaseInlineSlot() {
        lock (_domainLock) {
            if (--_inlineInFlight > 0) return;

            var drained = _inlineDrained;
            _inlineDrained = null;
            drained?.TrySetResult();
        }
    }

    internal int ActiveCount => _agents.Count(a => a.Value.Status is "Starting" or "Running");

    /// <see cref="TranscriptJournalSweep"/>'s live-agent check: a hashed transcript/PID-record file
    /// stem is live when some agent still in <see cref="_agents"/> hashes to it — true between an
    /// Antigravity turn's child exiting and the next one starting, when no PID record exists.
    internal bool IsLiveJournalStem(string stem) => _agents.Keys.Any(id => AgentFileNames.For(id) == stem);

    /// <see cref="AttachmentStore.SweepOrphans"/>'s live-agent check, same hash as the journal stem. An
    /// agent the loaded resume ledger names, or one whose files a ledgered continuation still uses, is
    /// live too: the sweep runs before any of them publishes.
    internal bool IsLiveAgentStem(string stem) =>
        _agents.Keys.Concat(_ledgerAgentIds).Any(id => AgentFileNames.For(id) == stem);

    /// The boot sweep's check for vendor resume state, which only the agent itself reopens: a continuation's
    /// predecessor is not kept for it.
    internal bool IsResumableAgentStem(string stem) =>
        _agents.Keys.Concat(_ledgerOwnIds).Any(id => AgentFileNames.For(id) == stem);

    internal SharedWorkspaceHolds    SharedWorkspaceHolds { get; }
    internal SharedWorkspaceCommands SharedWorkspaces     { get; }
    internal SetAgentPostureHandler  Postures             { get; }

    // A borrowed snapshot mirrors the user's checkout, so it answers as the checkout it mirrors. An agent being torn
    // down is neither live nor resumable: its teardown may be removing the tree.
    public (string Path, WorkLocation Work)? LiveWorktreeOf(string agentId) =>
        _agents.TryGetValue(agentId, out var agent) && agent.Status is not ("Completed" or "Failed") && !agent.IsCleanupStarted
            ? (agent.Worktree.Path, agent.BorrowedSnapshotSource is null ? agent.Work : WorkLocation.BorrowedCwd)
            : null;

    public (string Path, WorkLocation Work)? LedgerWorktreeOf(string agentId) =>
        !IsEnding(agentId) && TryReadLedger(agentId) is { EndCommittedAt: null } entry && !IsTombstone(entry)
            ? (entry.Launch.WorktreePath, entry.Launch.Work)
            : null;

    public bool NamesWorktree(string path) => NamesWorktree(path, except: null);

    bool NamesWorktree(string path, string? except) {
        var resolved = CanonicalPath.Resolve(path);
        bool Names(string candidate) => PathComparison.Equal(CanonicalPath.Resolve(candidate), resolved);

        // A ledger that cannot be read may name it, as the sweep assumes.
        return _agents.Values.Any(a => a.Id != except && !a.IsCleanupStarted && Names(a.Worktree.Path))
            || TryReadLedgers() is not { } entries
            || entries.Any(e => e.AgentId != except && KeepsItsDirectory(e) && !IsEnding(e.AgentId) && Names(e.Launch.WorktreePath));
    }

    public bool MayStillRun(string agentId) =>
        LiveWorktreeOf(agentId) is not null
     || !IsEnding(agentId) && (TryReadLedgers() is not { } entries
                            || entries.Any(e => e.AgentId == agentId && e.EndCommittedAt is null && !IsTombstone(e)));

    /// <summary>Both ledgers' entries, or null when either could not be read.</summary>
    IReadOnlyList<ResumeLedgerEntry>? TryReadLedgers() {
        try {
            return [.. ResumeLedger?.ReadAll() ?? [], .. ParticipantLedger?.ReadAll() ?? []];
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            LogResumeLedgerFailed(ex, "reading", "*");
            return null;
        }
    }

    bool IsEnding(string agentId) => _agents.TryGetValue(agentId, out var agent) && agent.IsCleanupStarted;

    /// <summary>Only a tree this daemon created is ever removed, and only while no shared workspace holds it and no
    /// other agent runs in it or would resume there: with the holds file unreadable, the holds cannot prove the
    /// second.</summary>
    bool MayRemoveWorktree(WorkLocation work, string path, string agentId) =>
        work == WorkLocation.OwnedWorktree && !SharedWorkspaceHolds.IsHeld(path) && !NamesWorktree(path, except: agentId);

    async Task<bool?> RemoveUnlessHeldAsync(WorkLocation work, WorktreeInfo worktree, string agentId) =>
        MayRemoveWorktree(work, worktree.Path, agentId) ? await RemoveOwnedWorktreeAsync(worktree, agentId) : null;

    /// <summary>A launch that published no agent leaves any workspace it joined and, when it created its tree, removes
    /// it. An id a live incarnation still holds keeps that incarnation's place. Never throws.</summary>
    async Task LeaveFailedLaunchAsync(string agentId, WorkLocation work, WorktreeInfo? worktree, bool createdWorktree) {
        try {
            await SharedWorkspaces.LeaveAsync(
                _agents.ContainsKey(agentId) ? null : agentId,
                createdWorktree && worktree is not null ? () => RemoveUnlessHeldAsync(work, worktree, agentId) : null);
        } catch (Exception ex) {
            LogCleanupStepFailed(ex, "leaving the workspace of a failed launch", agentId);
        }
    }

    /// Mutation FIRST, Pulse() second — always (a pulse published before its mutation lets a
    /// subscriber read the new version, snapshot the OLD state, and wait forever). These
    /// helpers are the only writers of agent status and registry membership, so the ordering
    /// cannot be forgotten at a call site.
    internal void SetAgentStatus(AgentInstance agent, string status) {
        lock (_membership) {
            agent.Status = status;
            _activeCountVersion++;
        }
        _statusNotifier.Pulse();
    }

    /// Completed at a stop's start, so nothing here treats the agent as live while it ends.
    void MarkStopping(AgentInstance agent) {
        lock (_membership) {
            agent.StatusBeforeStop ??= agent.Status;
            agent.Status = "Completed";
            _activeCountVersion++;
        }
        _statusNotifier.Pulse();
    }

    internal void PublishAgent(AgentInstance agent) {
        lock (_membership) {
            _agents[agent.Id] = agent;
            _activeCountVersion++;
        }
        _statusNotifier.Pulse();
    }

    internal void UnpublishAgent(string agentId) {
        lock (_membership) {
            _agents.TryRemove(agentId, out _);
            _activeCountVersion++;
        }
        _statusNotifier.Pulse();
    }

    internal (int Count, long Version) ActiveCountSnapshot() {
        lock (_membership) return (ActiveCount, _activeCountVersion);
    }

    /// <summary>Advances under <see cref="_membership"/> with every write that can change
    /// <see cref="ActiveCount"/>, so the server keeps the reading with the highest version.</summary>
    long _activeCountVersion;

    /// <summary>Held by every change of agent status, agent membership and pending launches, and by
    /// <see cref="BusyForStatus"/>, so that count is one consistent observation however launches overlap.</summary>
    readonly Lock _membership = new();

    internal void SetResolvedTitle(AgentInstance agent, string title) {
        if (agent.ResolvedTitle == title) return;
        agent.ResolvedTitle = title;
        _statusNotifier.Pulse();
    }

    /// The running model, learned after launch (Codex resolves it from its config). Mutate first,
    /// pulse second — same ordering as SetResolvedTitle — so the local status frame re-pushes and
    /// the desktop rail's model chip fills in.
    internal void SetResolvedModel(AgentInstance agent, string model) {
        if (agent.Model == model) return;
        agent.Model = model;
        _statusNotifier.Pulse();
    }

    /// The harness's slash commands, learned after launch. Mutate first, pulse second — same ordering
    /// as SetResolvedModel — so the local status frame re-pushes.
    internal void SetCommands(AgentInstance agent, IReadOnlyList<HostedAgentCommand> commands) {
        agent.Commands = commands;
        _statusNotifier.Pulse();
    }

    /// <summary>Only the session a fresh agent reported as its own started under this daemon: a request naming another
    /// one, such as an older session resumed inside the agent, may carry refusals this daemon never saw.</summary>
    AttributedAgent Attributed(AgentInstance agent, string canonicalSession) =>
        new(agent.Id, agent.PolicySnapshot, agent.ApprovalsReviewer, PersonDeadlineOf(agent),
            PolicyUnavailable: agent.PolicyUnavailable, BridgedSinceStart: FreshIn(agent, canonicalSession),
            Unattended: agent.Kind == LaunchKind.ReviewFlow, ContextServerId: agent.ContextServer?.ServerId);

    /// <summary>An app-server Codex on auto-review raises its person-lane prompts through the bridge rather
    /// than its own approval bridge, so they keep that bridge's fail-closed deadline.</summary>
    TimeSpan? PersonDeadlineOf(AgentInstance agent) =>
        agent is { ApprovalsReviewer: CodexApprovalsReviewers.AutoReview,
                   RuntimeTransport: CodexTransportDecision.AppServer }
            ? TimeSpan.FromSeconds(Math.Max(1, _config.CodexAppServerApprovalTimeoutSeconds))
            : null;

    static bool FreshIn(AgentInstance agent, string canonicalSession) =>
        agent is { BridgedSinceStart: true, SessionId: { } own } && PermissionWire.Canonical(own) == canonicalSession;

    /// The attribution ladder: the payload's agent id (raw, then canonical GUID), the resolved
    /// vendor session id, the worktree path — each rung only on exactly one live match. Live is
    /// "present in _agents"; teardown withdraws whatever was attributed during that window.
    internal AttributedAgent? HandleAttributePermission(PermissionAttribution query) {
        var canonicalSession = PermissionWire.Canonical(query.SessionId);
        if (canonicalSession is null) return null;

        var live = _agents.Values.ToList();

        if (query.AgentId is { Length: > 0 } rawId) {
            var raw = live.Where(a => string.Equals(a.Id, rawId, StringComparison.Ordinal)).ToList();
            if (raw.Count == 1) return Attributed(raw[0], canonicalSession);
            if (PermissionWire.Canonical(rawId) is { } canonicalId) {
                var canon = live.Where(a => PermissionWire.Canonical(a.Id) == canonicalId).ToList();
                if (canon.Count == 1) return Attributed(canon[0], canonicalSession);
            }
        }

        var bySession = live.Where(a => a.SessionId is { } s && PermissionWire.Canonical(s) == canonicalSession).ToList();
        if (bySession.Count == 1) return Attributed(bySession[0], canonicalSession);

        if (query.Cwd is { Length: > 0 } cwd) {
            var wanted = Path.TrimEndingDirectorySeparator(cwd);
            var byCwd = live.Where(a => string.Equals(
                Path.TrimEndingDirectorySeparator(a.Worktree.Path), wanted, RepoPathStore.PathComparison)).ToList();
            if (byCwd.Count == 1) return Attributed(byCwd[0], canonicalSession);
        }

        return null;
    }

    /// The bridge's attributed turn-boundary verdict for a PTY-hosted agent, whose runtime cannot
    /// attest its own turns. Lands on the live agent's clock; an id the daemon does not hold
    /// (torn down since the hook fired) is dropped. Either verdict proves a prompt reached it.
    void HandleInputWait(string agentId, bool waiting) {
        if (!_agents.TryGetValue(agentId, out var agent)) return;

        agent.ActivityClock.SetAwaitingInput(waiting);

        var unconfirmed = agent.Runtime.LaunchPromptUnconfirmed;
        agent.Runtime.NoteTurnRelayed();
        if (unconfirmed) _statusNotifier.Pulse();
    }

    /// The bridge's attributed notice that a subagent the daemon cannot count, a Codex child, is working. An id the
    /// daemon does not hold is dropped.
    void HandleSubagentWork(string agentId) {
        if (_agents.TryGetValue(agentId, out var agent)) agent.ActivityClock.NoteUncountedSubagentWork();
    }

    /// The bridge's attributed notice that a hosted agent's session started. An id the daemon does
    /// not hold (torn down since the hook fired) is dropped.
    void HandleSessionStart(string agentId) {
        if (_agents.TryGetValue(agentId, out var agent)) NoteSessionStarted(agent);
    }

    void NoteSessionStarted(AgentInstance agent) {
        var unconfirmed = agent.Runtime.LaunchPromptUnconfirmed;
        agent.Runtime.NoteSessionStarted();
        if (unconfirmed) _statusNotifier.Pulse();
    }

    internal Task WatchLaunchPromptForTest(AgentInstance agent) => WatchLaunchPromptAsync(agent);

    /// Republishes the agent once its launch prompt is found unconfirmed, so its chat can say so.
    async Task WatchLaunchPromptAsync(AgentInstance agent) {
        if (agent.Runtime.LaunchPromptDelivery is not { } delivery) return;

        try {
            if (agent.Runtime.LaunchPromptOverdue is { } overdue
             && await Task.WhenAny(overdue, delivery).ConfigureAwait(false) == overdue) _statusNotifier.Pulse();

            if (await delivery.ConfigureAwait(false) == LaunchPromptOutcome.NotConfirmed) _statusNotifier.Pulse();
        } catch (Exception) {
            // The runtime factory logs a faulted delivery.
        }
    }

    /// The bridge's attributed notice that a prompt was answered where the daemon cannot see:
    /// the vendor's own terminal. Keyed on the broker alone, so a request outliving its agent's
    /// table entry is still retired.
    void HandleToolSettled(string agentId, ToolSettledNotice notice) => _permissionBroker.WithdrawSettled(agentId, notice);

    /// The bridge's subagent report for a hosted Claude session: applied to the attributed agent's
    /// clock, then the shared expiry timer is rescheduled, announcing when the clock said the
    /// count changed. An id the daemon does not hold is dropped.
    void HandleSubagent(string agentId, string subagentId, bool live, long sentAtMs) {
        if (!_agents.TryGetValue(agentId, out var agent)) return;
        if (live && _time.GetUtcNow().ToUnixTimeMilliseconds() - sentAtMs > SubagentLiveReportFreshness.TotalMilliseconds) return;

        var changed = live
            ? agent.ActivityClock.SubagentSeen(subagentId, sentAtMs)
            : agent.ActivityClock.SubagentStopped(subagentId, sentAtMs);
        RescheduleSubagentExpiry(announce: changed);
    }

    /// The only code that touches the expiry timer and the only code that pulses status for
    /// subagents. Every clock is swept whatever its agent's status — a report taken while the agent
    /// was still Starting must expire on time once it runs — the timer is armed before anything is
    /// announced, and both happen under one lock hold: an id retired here is absent from the
    /// snapshot the pulse causes, and one that survived is inside the deadline just armed, however
    /// long this call was delayed. Every mutation is followed by a call, so the last call to run has
    /// seen the latest state and cannot overwrite a deadline a racing report set. Pulse only bumps a
    /// generation and releases waiters asynchronously, so holding the lock across it re-enters
    /// nothing.
    void RescheduleSubagentExpiry(bool announce) {
        lock (_subagentExpiryLock) {
            if (_subagentExpiryDisposed) return;
            BeforeSubagentSweepForTest?.Invoke();

            var       retired = false;
            TimeSpan? next    = null;
            foreach (var agent in _agents.Values) {
                var expiry = agent.ActivityClock.TakeSubagentExpiries();
                retired |= expiry.RetiredAny;
                if (expiry.NextDue is { } due && (next is null || due < next)) next = due;
            }

            _subagentExpiry.Change(next ?? Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            // A live subagent disarms the quiet timer. Marking here, before the pulse, lets the
            // same snapshot carry the cleared count and the wait it reveals.
            var markedQuiet = RescheduleQuietTurn(pulse: false);
            if (announce || retired || markedQuiet) _statusNotifier.Pulse();
        }
    }

    /// A running PTY agent with nothing on screen and no live subagent is between turns. The stop
    /// notice is what flips the flag immediately; this is the backstop when that notice never
    /// stuck. Output after the mark clears it, so a turn that is only quiet for a moment comes back.
    /// <paramref name="pulse"/> is false when the caller pulses after this returns, so a subagent
    /// sweep publishes once.
    bool RescheduleQuietTurn(bool pulse = true) {
        lock (_quietTurnLock) {
            if (_quietTurnDisposed) return false;

            var       marked = false;
            TimeSpan? next   = null;
            foreach (var agent in _agents.Values) {
                if (agent.Status != "Running" || !agent.Runtime.EmitsTerminalOutput) continue;
                if (agent.ActivityClock.TryMarkQuiet(AgentActivityClock.QuietTurn)) {
                    marked = true;
                    PersistWaitingSoon(agent.ActivityClock);
                    continue;
                }
                if (agent.ActivityClock.QuietDue(AgentActivityClock.QuietTurn) is { } due &&
                    (next is null || due < next))
                    next = due;
            }

            _quietTurn.Change(next ?? Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (pulse && marked) _statusNotifier.Pulse();
            return marked;
        }
    }

    internal PermissionPromptBroker PermissionBrokerForTest => _permissionBroker;
    internal void UnpublishAgentForTest(string agentId) => WithdrawAndUnpublish(agentId);

    void WithdrawAndUnpublish(string agentId) {
        _permissionBroker.WithdrawForAgent(agentId);
        UnpublishAgent(agentId);
    }

    /// <summary>The end/park reason for a resumable reviewer parked (not reaped). This
    /// exact string is BOTH the ack reason sent to the server's <c>ReportParticipantParked</c> AND the
    /// <see cref="AgentInstance.PendingEndReason"/> that tells <see cref="FinalizeAgentRunAsync"/> to
    /// SUPPRESS the hosted session-end — so it must match on both sides. Do not vary it.</summary>
    internal const string ReviewerParkedResumableReason = "reviewer_parked_resumable";

    /// <summary>The end reason of a server stop that keeps the session for a relaunch; like a park, the finalizer sends no
    /// <c>EndAgentSession</c> for it.</summary>
    internal const string StoppedKeepingSessionReason = "agent_stopped_keeping_session";

    /// <summary>The stop code an agent whose session was kept unregisters with, so the server can tell a keep from an end.</summary>
    internal const string KeptSessionStopDetail = "kept_session";

    /// <summary>The end reason stamped when the server REJECTS a park — the reviewer is
    /// then ended normally (session-end fires) rather than parked, so this must NOT be
    /// <see cref="ReviewerParkedResumableReason"/> (which would suppress that end).</summary>
    const string ReviewerParkRejectedReason = "reviewer_park_rejected";

    /// <summary>A review-flow agent on the Codex app-server transport, whose thread a later
    /// <c>thread/resume</c> can reopen, so it parks rather than ends. The kind check matters on its own:
    /// an interactive app-server agent has a thread too, but parking it ends its session for good.</summary>
    static bool IsResumableReviewer(AgentInstance a) =>
        a is { Kind: LaunchKind.ReviewFlow, RuntimeTransport: CodexTransportDecision.AppServer };

    /// <summary>The Running ReviewFlow agents the heartbeat should reap now, the daemon's backstop for a
    /// dead or disconnected server. A zero config value disables its rule.
    /// <para>The lifetime cap is two-tier: past lifetime plus one wedge ceiling it is absolute, so a
    /// runaway turn stays mortal; before that it takes only a reviewer at rest, with no held turn and no
    /// activity within <see cref="LifetimeReapQuietWindow"/>, since reaping mid-round burns the round and
    /// the busy signal arrives asynchronously.</para>
    /// <para>Never read the server's <see cref="AgentInstance.InactivityBoundSeconds"/> here: it is
    /// round-scoped, and applying it on the heartbeat would reap a healthy reviewer between rounds.</para>
    /// <para>Idle comes from <see cref="AgentActivityClock"/>, not <see cref="AgentInstance.LastOutputAt"/>
    /// (PTY-only) or a wall-clock delta.</para>
    /// <para>Selection only: an idle or wedge candidate carries the activity generation it was selected
    /// against, which <see cref="TryClaimReapAsync"/> re-validates inside the per-agent fence. An
    /// absolute-lifetime candidate is not fenced on activity.</para></summary>
    internal IReadOnlyList<ReapCandidate> FindReviewersToReap() {
        var result = new List<ReapCandidate>();

        // IsPrivate is excluded explicitly, matching the stuck-Starting sweep below rather than resting
        // on the (true today, but unenforced) fact that a local `kcap agent start --private` can never
        // carry LaunchKind.ReviewFlow. A private agent has no server-side row and no flow to heal, so
        // a daemon-internal backstop must not act on one.
        foreach (var a in _agents.Values) {
            if (a.Kind != LaunchKind.ReviewFlow || a.Status != "Running" || a.IsPrivate) continue;

            // One snapshot, one lock acquisition: the seq the claim is later fenced on belongs to the
            // same instant as the idle/age/turn fields the rule below decides from.
            var clock = a.ActivityClock.Snapshot();

            if (_config.ReviewerMaxLifetime > TimeSpan.Zero && clock.AgeMs > (ulong) _config.ReviewerMaxLifetime.TotalMilliseconds) {
                var graceMs = _config.ReviewerTurnWedgeCeiling > TimeSpan.Zero
                    ? (ulong) _config.ReviewerTurnWedgeCeiling.TotalMilliseconds
                    : 0UL;

                if (clock.AgeMs > (ulong) _config.ReviewerMaxLifetime.TotalMilliseconds + graceMs) {
                    // The hard ceiling is deliberately NOT activity-fenced: it fires regardless of how
                    // active the reviewer is (that is what "absolute" means here), so a delivery racing
                    // it must not abort it.
                    result.Add(new ReapCandidate(a, "reviewer_ttl_expired", clock.ActivitySeq, FencedOnActivity: false));
                    continue;
                }

                if (!clock.TurnInFlight && clock.IdleForMs > (ulong) LifetimeReapQuietWindow.TotalMilliseconds) {
                    result.Add(new ReapCandidate(a, "reviewer_ttl_expired", clock.ActivitySeq, FencedOnActivity: true));
                    continue;
                }
                // Held turn, or activity inside the quiet window (a delivered round whose busy
                // signal has not landed yet): deferred to the hard ceiling. Fall through so the
                // wedge rule still owns a frozen turn.
            }

            if (clock.TurnInFlight) {
                if (_config.ReviewerTurnWedgeCeiling > TimeSpan.Zero
                 && clock.IdleForMs > (ulong) _config.ReviewerTurnWedgeCeiling.TotalMilliseconds) {
                    result.Add(new ReapCandidate(a, "turn_wedged", clock.ActivitySeq, FencedOnActivity: true));
                }

                continue; // a held turn suppresses the plain idle rule outright
            }

            // A RESUMABLE hosted reviewer (app-server Codex, whose thread survives a
            // process teardown for a later thread/resume) that has been idle past the SHORT resumable
            // bound — and is not already mid-park — is PARKED rather than reaped: its slot is freed but
            // its Codex thread is kept. Checked here, BEFORE the 2h arm-B idle rule and inside the same
            // !clock.TurnInFlight region, so a resumable reviewer parks at ~10min instead of reaping at
            // 2h. A non-resumable reviewer (PTY / non-Codex) never satisfies the transport gate and
            // falls through to arm-B unchanged.
            //
            // No separate "channel-drained" clause: !TurnInFlight already means no active turn,
            // every input enqueue / turn transition / notification advances this same activity clock (so
            // idle past the bound already implies the input queue and transcript are quiescent — the
            // forwarder's unacked buffer flushes within its <=30s retry cadence, far under the bound),
            // and FencedOnActivity: true re-checks at claim that nothing has advanced since selection.
            if (IsResumableReviewer(a) && !a.ParkAttemptInFlight
                && _config.ReviewerResumableIdleTimeout > TimeSpan.Zero
                && clock.IdleForMs > (ulong) _config.ReviewerResumableIdleTimeout.TotalMilliseconds) {
                result.Add(new ReapCandidate(a, ReviewerParkedResumableReason, clock.ActivitySeq, FencedOnActivity: true) { Park = true });
                continue;
            }

            if (_config.ReviewerIdleTimeout > TimeSpan.Zero && clock.IdleForMs > (ulong) _config.ReviewerIdleTimeout.TotalMilliseconds)
                result.Add(new ReapCandidate(a, "reviewer_idle_expired", clock.ActivitySeq, FencedOnActivity: true));
        }

        return result;
    }

    /// <summary>One reap target as SELECTED, plus the evidence <see cref="TryClaimReapAsync"/> revalidates
    /// the selection against inside the per-agent fence.</summary>
    /// <param name="Agent">The instance selected — carried, not just its id, so the claim can prove the
    /// id still resolves to THIS incarnation rather than a relaunch that reused the name.</param>
    /// <param name="Reason">Which rule fired; becomes <see cref="AgentInstance.PendingEndReason"/> on a
    /// won claim, so server-side end attribution names the rule.</param>
    /// <param name="ActivityGeneration"><see cref="AgentActivityClock.ActivitySeq"/> at selection.</param>
    /// <param name="FencedOnActivity">Whether an activity advance since selection ABORTS this reap —
    /// true for the idle and wedge rules (both are "nothing has happened" claims, which a delivery
    /// falsifies), false for the absolute lifetime cap (which holds regardless of activity).</param>
    internal readonly record struct ReapCandidate(
            AgentInstance Agent, string Reason, ulong ActivityGeneration, bool FencedOnActivity) {
        public string Id => Agent.Id;

        /// <summary>When true, the heartbeat routes this candidate to the
        /// resumable-PARK path (<see cref="AgentOrchestrator.ParkReviewerAsync"/>) instead of the reap
        /// path: its daemon slot is freed like a reap, but its Codex app-server thread is kept alive
        /// (the hosted session-end is SUPPRESSED) for a later <c>thread/resume</c>. False for every
        /// reap rule (TTL / wedge / idle), which keep flowing to
        /// <see cref="AgentOrchestrator.ReapReviewerAsync"/> unchanged.</summary>
        public bool Park { get; init; }
    }

    // Surface 3: cached machine inventory, recomputed on a 6h in-memory cadence. Deliberately never
    // claims the on-disk nudge throttle stamp — that would starve the hook/CLI nudge surfaces.
    // BuildStatusReport only reads the cache (stays pure); the send path refreshes.
    static readonly TimeSpan HarnessInventoryTtl = TimeSpan.FromHours(6);
    readonly object _harnessInventoryGate = new();
    HarnessInventory? _harnessInventory;
    DateTimeOffset _harnessInventoryEvaluatedAt;

    /// <summary>Recomputes the cached harness inventory if it's never been evaluated or is older than
    /// <see cref="HarnessInventoryTtl"/>. Single-flight: the whole check-evaluate-publish runs under
    /// the gate, so overlapping report calls (periodic loop, OnRequestStatusReport, launch-stage,
    /// delivered-input) can't each probe, and a slower probe can't overwrite a newer one and reset the
    /// TTL to stale content. The evaluation is a handful of dir/PATH stats + a small JSON read, so
    /// holding the gate across it is cheap. Never throws, and a probe failure does NOT advance the
    /// timestamp — it retries on the next report rather than waiting a full TTL.</summary>
    void RefreshHarnessInventoryIfStale() {
        lock (_harnessInventoryGate) {
            if (_harnessInventory is not null &&
                _time.GetUtcNow() - _harnessInventoryEvaluatedAt < HarnessInventoryTtl) return;
            try {
                _harnessInventory = HarnessInventory.EvaluateCurrent(_configRoot, _harnesses, _time);
            } catch (Exception ex) {
                // Keep the last cached value (or null); inventory must never break the report path.
                _logger.LogDebug(ex, "Harness inventory evaluation failed — keeping last cached");
            }
            // Advance on success AND failure: a persistently-failing environment (e.g. a read-only
            // config dir) then backs off to the TTL instead of re-probing on every 60s send. The
            // evaluation's sub-probes are already defensive, so a throw here is rare/environmental.
            _harnessInventoryEvaluatedAt = _time.GetUtcNow();
        }
    }

    HarnessInventory? CurrentHarnessInventory() {
        lock (_harnessInventoryGate) return _harnessInventory;
    }

    /// <summary>The daemon's self-report snapshot — its authoritative
    /// <see cref="ActiveCount"/> plus the live-agent metadata and the kill-quarantine. Pure; the send
    /// loop + tests share it.</summary>
    internal DaemonStatusReport BuildStatusReport(string? echoNonce = null) {
        var (activeCount, activeCountVersion) = ActiveCountSnapshot();
        var recovery = TakeRecoverySnapshot();

        return new(activeCount, recovery.LiveAgents, [.. QuarantineSnapshot()],
            // Re-advertise the durable resolved-
            // candidates ledger on every self-report until the server prunes it per-entry via
            // AckResolvedCandidates. Epoch is the shipped per-boot _daemonEpoch.
            Epoch: _daemonEpoch,
            // The sequenced-command watermark counters
            // from the processor (LastProcessedSeq = contiguous terminal prefix; HighestAcceptedSeq =
            // highest accepted). Null before the processor exists; 0 on a fresh epoch (nothing accepted).
            LastProcessedSeq: _processor?.LastProcessedSeq,
            HighestAcceptedSeq: _processor?.HighestAcceptedSeq,
            // The per-platform startup-completeness signals.
            // StartupReapComplete is a computed roll-up; UnresolvedStartupCandidates always lists the
            // blocked known-id set so a completion-false report carries its reason; StartupDiscovery
            // surfaces the recordless-survivor marker-scan state (Pending/Complete/Failed on Linux,
            // NotApplicable off it). Additive/inert until the paired server PR consumes them.
            StartupReapComplete: recovery.StartupReapComplete,
            ResolvedStartupCandidates: [.. _resolvedLedger?.Snapshot() ?? []],
            UnresolvedStartupCandidates: [.. _orphanReaper?.BlockedCandidates() ?? []],
            StartupDiscovery: _orphanReaper?.CurrentDiscovery,
            // The resolved-candidates ledger's monotonic
            // high-water, so once sparse acks prune entries the server still knows the generation frontier.
            HighestResolutionGeneration: _resolvedLedger?.HighestResolutionGeneration,
            // Surface 3 (new-harness detection): the last cached machine inventory (null until the first
            // send refreshes it); the server raises the "installed but not configured" notification from it.
            HarnessInventory: CurrentHarnessInventory(),
            EchoNonce: echoNonce,
            ActiveCountVersion: activeCountVersion,
            ResumingAgents: recovery.Claims);
    }

    /// <summary>Attachments are reported too, so a reconnect does not reap one before its mod returns.</summary>
    string[] LiveAgentIds() => [
        .. _agents
            .Where(kvp => (kvp.Value.Status is "Starting" or "Running") && !kvp.Value.IsServerSilent)
            .Select(kvp => kvp.Key),
        .. _attachments?.Live.Select(a => a.AgentId) ?? []
    ];

    /// <summary>Whether a hosted agent here runs the session, under any id it goes by, or is the process: a hosted Claude
    /// can ask before its session is known here.</summary>
    bool Hosts(string canonicalSessionId, int pid) =>
        _agents.Values.Any(a => pid > 0 && a.Runtime.Pid == pid || SessionIdsOf(a).Any(id => SessionIds.Canonical(id) == canonicalSessionId));

    /// <summary>Under the ledger lock a resume publishes and its candidate settles under.</summary>
    internal RecoverySnapshot TakeRecoverySnapshot() {
        lock (_ledgerLock) return new([.. LiveAgentIds()], [.. BuildLiveAgents()], ResumingClaims(), ComputeStartupReapComplete());
    }

    /// <summary>The per-platform startup-reap-complete
    /// roll-up. A blocked known-id candidate (pending_marker / legacy_unresolvable /
    /// identity_unresolvable) always keeps it false. Otherwise completion is platform-specific:
    /// <list type="bullet">
    /// <item><b>Linux</b> — needs BOTH no blocked candidates AND one clean env-marker-scan pass
    /// (<see cref="MarkerScanState.Complete"/>): the scan is the only proof a recordless survivor was
    /// enumerated.</item>
    /// <item><b>Windows with <c>RecordlessSurvivorsImpossible</c></b> — trivially complete once the
    /// record pass leaves nothing blocked (the boot-chain attestation proves no recordless class
    /// exists).</item>
    /// <item><b>pre-W1 Windows + macOS</b> — record-pass-only completion (a weakened proof: there is no
    /// scan and no boot-chain guarantee, so "no blocked record-tracked candidates" is the best available
    /// signal).</item>
    /// </list></summary>
    internal bool ComputeStartupReapComplete() {
        if (ParticipantRecoveryPending()) return false;

        var blocked = _orphanReaper?.BlockedCandidates().Count ?? 0;
        if (blocked > 0) return false;
        if (OperatingSystem.IsLinux())
            return _orphanReaper?.CurrentDiscovery.MarkerScanState == MarkerScanState.Complete;
        if (OperatingSystem.IsWindows() && _recordlessSurvivorsImpossible) return true;
        return true; // pre-W1 Windows / macOS: record-pass-only completion (no blocked record-tracked candidates)
    }

    /// <summary>The single lifecycle-state read
    /// (confirmed-death precedence Live &gt; Quarantined &gt; Dead) over the same collections
    /// <see cref="CleanupAgentAsync"/> + <see cref="AgentKillQuarantine"/> mutate. The design mandates that a
    /// duplicate CommandAck's CurrentState be read so a teardown racing the read can NEVER surface a transient
    /// false Dead. This read is lock-free (it does not take the per-agent lifecycle lock) and is SOUND ONLY
    /// BECAUSE OF THE SHIPPED CleanupAgentAsync ORDERING INVARIANT: the confirmed-death teardown adds the
    /// surviving child to <c>_quarantine</c> BEFORE removing it from <c>_agents</c> (AgentOrchestrator.cs —
    /// "Add to quarantine BEFORE removing from _agents so EffectiveCount never dips"), so an agent is
    /// CONTINUOUSLY present in <c>_agents ∪ _quarantine</c> from spawn until its quarantine entry is drained
    /// (RetryQuarantineOnceAsync) — there is no window where a live/tearing-down agent is absent from both,
    /// hence no transient false Dead. Dead is returned only after the genuine drain (confirmed death). If that
    /// ordering invariant is ever broken, this must instead take the per-agent lifecycle lock. NotFound
    /// collapses to Dead here (see the appendix note) — both satisfy confirmed-absence.</summary>
    /// <summary>Evaluates the reviewer certification arm-by-arm so a rejection can NAME the one that
    /// failed. Extracted and internal so the arms are unit-testable — the previous inline expression
    /// collapsed four distinguishable conditions into one boolean and one message, and that message
    /// actively misdirected: it reported the certification revision (which matches on every one of
    /// these paths) and told the operator to update a CLI that was usually fine.
    ///
    /// <para><c>Transient</c> marks the arms a retry resolves (a reconnect, a failed probe, a
    /// re-advertisement) so the caller codes them retryable; the arms a retry cannot fix (vendor,
    /// policy version, CLI out of range) stay terminal and demand an operator action.</para></summary>
    /// <summary>A scratch reviewer sees nothing but its prompt, so a scratch launch that also names a
    /// repository, a borrowed checkout, a base ref or attachments is refused rather than half-honoured.</summary>
    internal static string? ScratchLaunchRejection(LaunchAgentCommand cmd) {
        if (!cmd.ScratchWorkspace) return null;
        if (cmd.Kind != LaunchKind.ReviewFlow) return "A scratch workspace is only for a review-flow reviewer.";
        if (!string.IsNullOrEmpty(cmd.RepoPath) || cmd.Borrowed || cmd.BorrowCwd is not null
         || cmd.BaseRef is not null || cmd.AttachmentIds is { Length: > 0 })
            return "A scratch-workspace launch must name no repository, borrowed checkout, base ref or attachments.";
        return null;
    }

    internal static (bool Ok, string Reason, bool Transient) EvaluateReviewerCertification(
            string vendor, string? probedVersion, string? currentConnectionId,
            ReviewerCertificationRequirement certification) {
        if (!string.Equals(certification.Vendor, vendor, StringComparison.Ordinal))
            return (false, $"the launch is for '{vendor}' but the certification is for '{certification.Vendor}'", false);

        if (!string.Equals(currentConnectionId, certification.ExpectedDaemonConnectionId, StringComparison.Ordinal))
            return (false, "this daemon reconnected after the certification was issued " +
                           "(connection id changed) — retry the flow", true);

        if (!string.Equals(certification.RequiredLauncherPolicyVersion,
                DaemonRunner.ClaudeLauncherPolicyVersion, StringComparison.Ordinal))
            return (false, $"the server requires launcher policy '{certification.RequiredLauncherPolicyVersion}' " +
                           $"but this daemon implements '{DaemonRunner.ClaudeLauncherPolicyVersion}' — " +
                           "update kcap and restart the daemon", false);

        // A NULL advertised version means the registration-time probe failed — a transient condition,
        // not evidence the CLI changed. This arm exists to catch a CLI SWAP between advertisement and
        // launch, and null-vs-value is not a swap. Treating it as one rejected every launch for the
        // daemon's lifetime, and restarting on a loaded host merely re-poisoned the advertisement.
        // A null advertised value falls through to the range check below, which is the real gate.
        // A failed LAUNCH probe is its own condition, classified before the swap arm: otherwise a
        // timeout reads as "the CLI changed, restart", when nothing changed and restarting repeats
        // it. Fails closed either way; only the diagnosis and remedy differ.
        if (string.IsNullOrEmpty(probedVersion))
            return (false, $"could not read the installed {vendor} CLI version (the version probe " +
                           "failed or timed out) — this is usually transient under load; retry the flow", true);

        // Range BEFORE swap: an out-of-range replacement would otherwise be told only to retry,
        // and the re-advertisement behind that retry carries the same out-of-range version.
        if (!DaemonRunner.CliVersionAllowed(probedVersion, certification.AllowedCliRanges))
            return (false, $"the installed {vendor} CLI '{probedVersion}' is outside the " +
                           $"server's allowed range '{certification.AllowedCliRanges}'", false);

        // A missing advertised version means the registration probe failed — not evidence of a CLI
        // swap, which is all this arm exists to catch. It falls through to the range check above.
        // Null or empty: declared non-nullable, but populated from a probe returning null over JSON.
        // The remedy is a retry, never a restart: the rejection re-advertises the installed version
        // on the live connection, while a restart tears down every hosted agent.
        if (!string.IsNullOrEmpty(certification.ExpectedCliVersion) &&
            !string.Equals(probedVersion, certification.ExpectedCliVersion, StringComparison.Ordinal))
            return (false, $"the installed {vendor} CLI is '{probedVersion}' but this daemon " +
                           $"advertised '{certification.ExpectedCliVersion}' at registration — " +
                           "the daemon is re-advertising the installed version; retry the flow", true);

        return (true, "", false);
    }

    /// <summary>Periodic discovery retries failed probes and publications even
    /// when the installed vendor list is unchanged.</summary>
    internal void RefreshAgentDiscovery() {
        var installed = _runtimeFactories.Values.Where(f => f.IsAvailable())
            .Select(f => f.Vendor).OrderBy(v => v, StringComparer.Ordinal);
        if (Volatile.Read(ref _discoveryPublicationPending) || Volatile.Read(ref _unattendedClassificationPending)
         || !installed.SequenceEqual(_config.SupportedVendors ?? []))
            RefreshAdvertisedCapabilities("agent discovery", probeCatalogs: false, rediscoverVendors: true);
    }

    /// <summary>Re-probes <paramref name="vendor"/>'s catalog alone. Every other vendor is left out, since probing
    /// one whose own probe is still stuck would turn it away and have it ask for a retry in turn.</summary>
    internal void RefreshVendorCatalog(string vendor, string reason) {
        _catalogRetries[vendor] = 0;
        RefreshAdvertisedCapabilities(reason, probeCatalogs: false);
    }

    /// <summary>Refreshes installed vendors, reviewer capabilities and catalogs through one coalescing lane.</summary>
    /// <param name="republishUnchanged">Re-send even when the local advertisement already
    /// reads the same, for a caller that knows the server's copy differs.</param>
    /// <param name="probeCatalogs">False for a caller with no reason to think a model catalog changed,
    /// which then spawns no catalog probe.</param>
    /// <param name="rediscoverVendors">Re-evaluate launchable vendors after an environment or installation change.</param>
    internal void RefreshAdvertisedCapabilities(string reason, bool republishUnchanged = false, bool probeCatalogs = true, bool rediscoverVendors = false) {
        // Sticky rather than captured by the delegate: a request folded into a running pass reruns
        // THAT pass's delegate, which would otherwise carry the earlier caller's answer.
        if (republishUnchanged) Interlocked.Exchange(ref _republishRequested, 1);
        else if (probeCatalogs) Interlocked.Exchange(ref _catalogProbeRequested, 1);
        if (rediscoverVendors) Interlocked.Exchange(ref _rediscoveryRequested, 1);

        _capabilityRefresh.Trigger(
            async () => {
                var republish    = Interlocked.Exchange(ref _republishRequested, 0) == 1;
                var probeCatalog = Interlocked.Exchange(ref _catalogProbeRequested, 0) == 1;
                var rediscover   = Interlocked.Exchange(ref _rediscoveryRequested, 0) == 1;

                var vendorsChanged = false;
                if (rediscover) {
                    if (Volatile.Read(ref _discoveryPublicationPending)) {
                        republish = true;
                        probeCatalog = true;
                    }
                    var installed = _runtimeFactories.Values.Where(f => f.IsAvailable())
                        .Select(f => f.Vendor).OrderBy(v => v, StringComparer.Ordinal).ToArray();
                    vendorsChanged = !installed.SequenceEqual(_config.SupportedVendors ?? []);
                    if (vendorsChanged) {
                        Volatile.Write(ref _discoveryPublicationPending, true);
                        _config.SupportedVendors = installed;
                        _config.AcpPresetVendors = installed.Where(AcpPermissionPresets.RoutedVendors.Contains).ToArray();
                        _config.PermissionModeVendors = ClaudePermissionModePolicy.AdvertisedVendors(installed);
                        _config.PrReviewVendors = DaemonRunner.AdvertisedPrReviewVendors(_runtimeFactories.Values);
                        probeCatalog = true;
                    }
                    if (vendorsChanged || Volatile.Read(ref _unattendedClassificationPending)) {
                        DaemonRunner.SeedReviewerFloors(_config.Store.StateDirectory(_config.Name), _config);
                        var classifications = DaemonRunner.ClassifyUnattendedVendors(_runtimeFactories.Values);
                        var unattended = DaemonRunner.AdvertisedUnattendedVendors(classifications);
                        if (!unattended.SequenceEqual(_config.UnattendedVendors ?? []))
                            Volatile.Write(ref _discoveryPublicationPending, true);
                        _config.UnattendedVendors = unattended;
                        Volatile.Write(ref _unattendedClassificationPending,
                            classifications.Any(s => s.ProbeFailed));
                    }
                }

                var codex = CommitCodexResolution();

                var current   = _config.UnattendedVendorCapabilities;
                var fresh     = DaemonRunner.RetainAdvertisedVersions(current,
                    DaemonRunner.ComputeUnattendedVendorCapabilities(_runtimeFactories.Values, _config, codex, _config.UnattendedVendors), codex);

                var previousCatalog   = _config.VendorModels;
                var previousByAccount = _config.VendorModelsByAccount;
                var supported         = _config.SupportedVendors ?? [];
                var retried           = new HashSet<string>(StringComparer.Ordinal);
                foreach (var vendor in _catalogRetries.Keys)
                    if (_catalogRetries.TryRemove(vendor, out _)) retried.Add(vendor);
                var catalogVendors    = _runtimeFactories.Values
                    .Where(f => supported.Contains(f.Vendor, StringComparer.Ordinal))
                    .Where(f => probeCatalog
                        ? f.CatalogFingerprintPaths.Count > 0 || (previousCatalog?.ContainsKey(f.Vendor) ?? false)
                       || _config.LateCatalogKeys.ContainsKey(f.Vendor)
                        : retried.Contains(f.Vendor))
                    .Select(f => f.Vendor)
                    .ToArray();
                var accountFactory = probeCatalog ? VendorModelCatalogs.AccountFactory(_runtimeFactories.Values, supported) : null;
                var accounts       = accountFactory is null ? [] : VendorModelCatalogs.AccountsIn(AccountsSnapshot());
                // Fingerprinted before the probe, as at startup: the watcher starts watching an added
                // account from this, so a write between the probe and that start still reads as a change.
                if (accountFactory is not null)
                    _config.VendorCatalogBaselines = VendorModelCatalogs.WithAccountBaselines(_config.VendorCatalogBaselines, accountFactory, accounts);

                var vendorProbe = catalogVendors.Length == 0
                    ? null
                    : VendorModelCatalogs.ProbeAsync(_runtimeFactories.Values, catalogVendors, _shutdownCts.Token);
                var accountProbe = accounts.Count == 0
                    ? null
                    : VendorModelCatalogs.ProbeByAccountAsync(accountFactory!, accounts, _shutdownCts.Token);
                await Task.WhenAll(vendorProbe ?? Task.CompletedTask, accountProbe ?? Task.CompletedTask);

                var mergedCatalog = vendorProbe is null
                    ? previousCatalog
                    : VendorModelCatalogs.Merge(previousCatalog, await vendorProbe);
                // Read after the probes: an account removed while its probe ran is not advertised.
                var live = VendorModelCatalogs.AccountsIn(AccountsSnapshot()).Select(a => a.AccountId).ToHashSet(StringComparer.Ordinal);
                var mergedByAccount = VendorModelCatalogs.MergeByAccount(
                    previousByAccount, accountProbe is null ? new Dictionary<string, VendorModelOption[]>() : await accountProbe, live);
                var catalogChanged  = !VendorModelCatalogs.Equal(previousCatalog, mergedCatalog)
                                   || !VendorModelCatalogs.Equal(previousByAccount, mergedByAccount);
                var unacknowledged = _config.AcknowledgedCodexResolution.Generation != codex.Generation;

                var hostedChanged  = _server.HostedVendorCapabilitiesChanged(new UnattendedAdvertisement(fresh, codex));

                if (!vendorsChanged && !republish && !catalogChanged && !unacknowledged && !hostedChanged && current is not null && current.SequenceEqual(fresh)) return;

                _config.Advertise(fresh, codex);
                // One reference swap: status serializers on other threads may be enumerating the old one.
                // Pulsed before the send so a failed one cannot keep the change from local subscribers.
                if (catalogChanged) {
                    _config.VendorModels          = mergedCatalog;
                    _config.VendorModelsByAccount = mergedByAccount;
                    _statusNotifier.Pulse();
                }
                LogReAdvertising(_logger, reason,
                    string.Join(", ", fresh.Select(c => $"{c.Vendor} {c.CliVersion ?? DaemonRunner.UnknownCliVersion}")));
                // The change concerns the daemon alone: re-registering every agent would drop readiness and
                // resync every terminal mirror.
                await _server.AdvertiseCapabilitiesAsync();
                if (rediscover) Volatile.Write(ref _discoveryPublicationPending, false);
            },
            ex => _logger.LogDebug(ex,
                "Capability refresh ({Reason}) failed; the next registration or launch re-evaluates it.", reason));
    }

    /// <summary>Resolves the Codex switch and commits the result when it differs from the committed
    /// one, under the next generation. New launches route on it from the moment it is swapped in.</summary>
    CodexTransportResolution CommitCodexResolution() {
        var committed  = _config.CodexResolution;
        string? problem = null;
        var resolved   = CodexTransportResolution.Read(
            committed.Generation + 1, _config.ReadExperimentalSettings, () => DaemonRunner.ProbeCliVersion(_harnesses.LaunchCommand(HarnessId.Codex, _config.CodexPath)),
            unreadable => { problem = unreadable; return committed; },
            _config.CodexAppServerByDefault);

        if (problem is not null && problem != _config.ExperimentalSettingsProblem) LogUnreadableSettings(_logger, problem);
        _config.ExperimentalSettingsProblem = problem;
        if (resolved.SameStateAs(committed)) return committed;

        _config.CodexResolution = resolved;
        LogCodexResolution(_logger, resolved.Generation, resolved.SwitchOn, resolved.ByDefault, resolved.Active, resolved.InactiveReason ?? "");
        _statusNotifier.Pulse();
        return resolved;
    }

    /// <summary>Test seam: the most recently scheduled capability refresh, for awaiting quiescence.</summary>
    internal Task CapabilityRefreshForTest => _capabilityRefresh.Current;

    /// <summary>The host's accounts as last published; the per-account catalogs follow it.</summary>
    internal Func<AccountsSnapshotDto?> AccountsSnapshot { get; set; }

    /// <summary>The label the registry gives <paramref name="accountId"/> now; <paramref name="launchLabel"/>
    /// when the snapshot has no such row.</summary>
    string? CurrentAccountLabel(string? accountId, string? launchLabel) =>
        accountId is not null && AccountsSnapshot()?.Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal)) is { } row
            ? row.Label
            : launchLabel;

    (string Id, string Label)[]? _accountLabels;

    /// <summary>Status rows carry <see cref="CurrentAccountLabel"/>, so a relabel must wake status subscribers.
    /// Only a label change pulses: reading updates republish the snapshot every few seconds.</summary>
    internal void OnAccountsChanged(AccountsSnapshotDto snapshot) {
        (string Id, string Label)[] labels = [.. snapshot.Accounts.Select(a => (a.Id, a.Label))];
        var previous = _accountLabels;
        _accountLabels = labels;
        if (previous is null || !previous.SequenceEqual(labels)) _statusNotifier.Pulse();
    }

    readonly AccountReadingSink? _readings;
    readonly DaemonRecorder? _recorder;

    /// <summary>Terminal sessions steered through the kcap-steering mod. Never in <see cref="_agents"/>: the daemon
    /// started none of them, so nothing that launches, resumes, counts, reaps or tears down hosted agents applies.</summary>
    readonly ModAttachments? _attachments;

    /// <summary>
    /// Re-sends the daemon's capabilities, capacity among them, so the server's copy of a field that
    /// changed at runtime is overwritten. Rides the capability refresh so a burst of changes
    /// coalesces and the last publication carries the newest config.
    /// </summary>
    internal void RepublishRegistration(string reason) => RefreshAdvertisedCapabilities(reason, republishUnchanged: true);

    /// <summary>Re-resolves the experimental switches and re-advertises what they change, without
    /// re-probing any model catalog.</summary>
    internal void RefreshExperimentalSettings(string reason) => RefreshAdvertisedCapabilities(reason, probeCatalogs: false);

    internal AgentLiveness ReadLiveness(string agentId) {
        // Order matters: check _agents first (Live/Quarantined-by-status), then _quarantine, then Dead.
        // The add-to-quarantine-before-remove-from-_agents invariant makes this ordering false-Dead-free.
        if (_agents.TryGetValue(agentId, out var a))
            return a.Status is "Starting" or "Running" ? AgentLiveness.Live : AgentLiveness.Quarantined;
        if (_quarantine?.IsQuarantined(agentId) == true) return AgentLiveness.Quarantined;
        return AgentLiveness.Dead;
    }

    /// <summary>The kill-quarantine snapshot for the status report.</summary>
    internal IReadOnlyList<QuarantinedAgentInfo> QuarantineSnapshot() => _quarantine?.Snapshot() ?? [];

    /// <summary>The daemon's admission gate — EVERY live registry entry
    /// (not just Starting/Running — a Completed/Failed agent still mid-teardown holds its slot until
    /// CleanupAgentAsync's count-preserving remove) PLUS unconfirmed-death quarantined ones. Using the
    /// full <c>_agents.Count</c> (rather than <see cref="ActiveCount"/>, whose Starting/Running meaning is
    /// the wire contract) keeps a slot reserved across the whole teardown, so a concurrent launch can't
    /// observe a transiently-freed slot and over-admit. A persistent kill/record-write failure shrinks
    /// admission (fails closed) rather than minting processes beyond the budget.</summary>
    internal int EffectiveCount => _agents.Count + (_quarantine?.Count ?? 0);

    readonly Lock _capacityLock = new();
    int _capacityReservations;

    /// <summary>A slot held from a launch's capacity check until it publishes, so concurrent launches
    /// awaiting their handshakes cannot all pass the last free slot. Null when the daemon is full;
    /// <see cref="DaemonConfig.MaxConcurrentAgents"/> 0 is unlimited and never refuses.</summary>
    CapacityReservation? TryReserveCapacity() {
        lock (_capacityLock) {
            if (_config.MaxConcurrentAgents > 0 && EffectiveCount + _capacityReservations >= _config.MaxConcurrentAgents)
                return null;

            _capacityReservations++;
            return new CapacityReservation(this);
        }
    }

    /// <summary>Released exactly once: on dispose, or by <see cref="Publish"/>, which hands the slot to
    /// the published agent under the same lock the check reads.</summary>
    sealed class CapacityReservation(AgentOrchestrator owner) : IDisposable {
        bool _released;

        public void Publish(AgentInstance agent) {
            lock (owner._capacityLock) {
                owner.PublishAgent(agent);
                Release();
            }
        }

        public void Dispose() {
            lock (owner._capacityLock) Release();
        }

        void Release() {
            if (_released) return;
            _released = true;
            owner._capacityReservations--;
        }
    }

    /// <summary>Written into each child's <see cref="HostedAgent.DaemonIdVar"/> marker, for the env-marker scan.</summary>
    static string ComputeDaemonId(string name) => HostedAgent.DaemonId(name);

    /// <summary>Capture the child's
    /// EXACT start-identity ONCE, store it on the agent (teardown reuses it — never re-captures a
    /// possibly-recycled pid), and persist the durable PID record FAIL-CLOSED. A write failure (I/O)
    /// or a live-but-unidentifiable child THROWS — caught by the post-insert single-flight cleanup, so
    /// a spawned child we cannot durably track never stays admitted holding capacity. A non-live/
    /// degenerate pid (already gone, or pid&lt;=0) has nothing to track, so it returns cleanly rather
    /// than failing an already-doomed launch.
    ///
    /// <paramref name="capturedStartIdentity"/> is the runtime's own natively-captured identity
    /// (<see cref="IHostedAgentRuntime.StartIdentity"/>) — non-null on Unix (post-L1): the shim
    /// captures (or definitively fails to capture) identity INSIDE pty_spawn, immediately post-fork,
    /// which is the ONLY correct place to read it (the capture-binding rule — a post-hoc re-capture
    /// here could adopt an unrelated process if the pid was already recycled by the time we get here).
    /// Null means the runtime never captures this way (Windows; the ACP runtime has no PTY at all) —
    /// that path falls back to the ORIGINAL post-hoc <see cref="ProcessIdentity.Capture"/>, unchanged
    /// from before this task.</summary>
    void PersistPidRecordOrThrow(AgentInstance agent, int pid, string? capturedStartIdentity) {
        if (_pidRecords is null) return;

        if (capturedStartIdentity is not null) {
            // Unix (post-L1): NEVER re-capture — capturedStartIdentity is already the exact token
            // read by the shim immediately after the child existed. "" is a deliberate,
            // well-formed "identity_unavailable" record (capture was attempted and failed), NOT a
            // launch failure — see UnixPtyProcess's design note for why agent.StartIdentity is set
            // to "" rather than left null: CleanupAgentAsync's teardown check
            // (`agent.StartIdentity is { } startIdentity && ... MatchesTri(pid, startIdentity) != false`)
            // treats "" as permanently uncomparable (MatchesTri returns null — no ':' scheme
            // separator), which is exactly "ambiguity never kills": a still-alive
            // identity-unavailable agent gets quarantined and retried, never silently dropped.
            //
            // The record's identity_kind makes "" a well-formed, distinguishable
            // IdentityUnavailable marker rather than an inferred-from-emptiness convention.
            agent.StartIdentity = capturedStartIdentity; // "" is intentional, not a bug

            var identityKind = capturedStartIdentity.Length == 0
                ? PidIdentityKind.IdentityUnavailable
                : PidIdentityKind.Present;

            _pidRecords.Write(new AgentPidRecord(
                agent.Id, pid, capturedStartIdentity, identityKind, agent.Kind.ToString(), agent.Vendor,
                agent.FlowRunId, agent.FlowRole, _daemonId, _daemonEpoch, _time.GetUtcNow()));

            return;
        }

        // Legacy path (Windows / ACP runtimes with no shim-based capture): unchanged behavior.
        var identity = ProcessIdentity.Capture(pid);
        if (identity is null) {
            if (ProcessIdentity.IsAlive(pid))
                throw new InvalidOperationException(
                    $"Could not capture start-identity for live agent {agent.Id} (pid {pid}) — failing launch closed");

            return; // no live capturable process → nothing to record or leak
        }

        agent.StartIdentity = identity;

        // Write throws on I/O failure → propagates → post-insert single-flight cleanup (fail closed):
        // a spawned, capturable child we cannot durably record must not stay admitted without a record.
        // This legacy path only reaches here with a non-null capture (see the guard above) — always Present.
        _pidRecords.Write(new AgentPidRecord(
            agent.Id, pid, identity, PidIdentityKind.Present, agent.Kind.ToString(), agent.Vendor,
            agent.FlowRunId, agent.FlowRole, _daemonId, _daemonEpoch, _time.GetUtcNow()));
    }

    /// <summary>Delete an agent's PID record after its death is confirmed (teardown / confirmed reap).</summary>
    void DeletePidRecord(string agentId) => _pidRecords?.Delete(agentId);

    /// <summary>Test seams (this daemon's PID-record store) so a unit test can seed/inspect records
    /// without a real launch. Never used in production.</summary>
    internal void WritePidRecordForTest(AgentPidRecord record)     => _pidRecords?.Write(record);
    internal void DeletePidRecordForTest(string agentId)           => DeletePidRecord(agentId);
    internal IReadOnlyList<AgentPidRecord> PidRecordsForTest()      => _pidRecords?.ReadAll() ?? [];

    /// <summary>Test-only: the per-daemon record root, so a test can build the store a NEXT BOOT would
    /// build over the same state dir (the shutdown-orphan handoff).</summary>
    internal string PidRecordRootForTest                            => _pidRecordRoot;
    internal AttachmentStore AttachmentStore                        => _attachmentStore;
    internal string DaemonIdForTest                                 => _daemonId;
    internal string DaemonEpochForTest                             => _daemonEpoch;
    internal bool   RecordlessSurvivorsImpossibleForTest           => _recordlessSurvivorsImpossible;

    /// <summary>The resolved-candidates ledger's
    /// un-acked snapshot, so a test can assert the confirmed-gone hooks (quarantine drain / StopAgent
    /// fallback / record pass) emitted positive per-id death evidence. Never used in production.</summary>
    internal IReadOnlyList<ResolvedStartupCandidate> ResolvedLedgerSnapshotForTest => _resolvedLedger?.Snapshot() ?? [];

    /// <summary>Honor the server's per-entry
    /// AckResolvedCandidates prune (sparse, deliver-once). SYNCHRONOUS — the ledger's <c>Ack</c> is a
    /// synchronous void, so this stays void (a <c>void</c> event/receive seam is never awaited).</summary>
    internal void HandleAckResolvedCandidates(AckResolvedCandidates ack) => _resolvedLedger?.Ack(ack.Entries ?? []);

    /// <summary>Test seam: seed a resolved-candidate ledger entry so a test can drive the advertise/ack
    /// prune path without a real confirmed-death hook. Never used in production.</summary>
    internal ResolvedStartupCandidate SeedResolvedCandidateForTest(string agentId, string oldEpoch)
        => _resolvedLedger!.Upsert(agentId, oldEpoch, null, null);

    /// <summary>Test seam: route an ack through the SYNCHRONOUS <see cref="HandleAckResolvedCandidates"/>
    /// handler (no await — the ledger Ack is void). Never used in production.</summary>
    internal void HandleAckResolvedCandidatesForTest(AckResolvedCandidates ack) => HandleAckResolvedCandidates(ack);

    /// <summary>Test seam: seed a kill-quarantine entry so a test can drive the drain hook without a
    /// real launch+teardown. Mirrors <see cref="WritePidRecordForTest"/>; never used in production.</summary>
    internal void QuarantineForTest(AgentKillQuarantine.Entry entry) => _quarantine?.Add(entry);

    /// <summary>Test seam — persist a marker-candidate source
    /// so a test can assert it surfaces as a <c>pending_marker</c> blocked candidate (keeping
    /// <see cref="ComputeStartupReapComplete"/> false) without a real recordless survivor. The pid is
    /// irrelevant: <see cref="OrphanReaper.BlockedCandidates"/> lists every persisted source WITHOUT a
    /// liveness check, and the assertion reads the blocked surface directly via
    /// <see cref="BuildStatusReport"/> (no scan runs, so the dead pid is never resolved away). Never used
    /// in production.</summary>
    internal void SeedPendingMarkerCandidateForTest(string agentId, string oldEpoch) =>
        _markerCandidates!.Write(new MarkerCandidate(agentId, _daemonId, oldEpoch, 999_999));

    /// <summary>Looks up a persisted PID record by agent id, or null if none exists. Read-only and
    /// policy-free — shared by the reap below and by the local-stop protection check in
    /// AgentOrchestrator.LocalIpc.cs, which decides whether to reap at all before this ever runs.</summary>
    internal AgentPidRecord? FindPidRecord(string agentId) {
        if (_pidRecords is null) return null;

        var record = _pidRecords.ReadAll().FirstOrDefault(r => r.AgentId == agentId);

        return record.AgentId == agentId ? record : null;
    }

    /// <summary>The caller had no in-memory agent for
    /// this id — consult the PID record and, if a live process still matches its EXACT identity (and,
    /// on Unix, carries the expected <c>KCAP_AGENT_ID</c> env — ambiguity spares), reap it by identity
    /// and delete the record on confirmed death. This makes the server's registry-independent S2 stop
    /// effective even against a NEW daemon incarnation that never knew the agent in memory. True when no
    /// survivor is left: none was recorded, or the recorded one is confirmed gone.</summary>
    async Task<bool> TryStopByPidRecordAsync(string agentId) =>
        FindPidRecord(agentId) is not { } record || await StopByPidRecordAsync(record);

    async Task<bool> StopByPidRecordAsync(AgentPidRecord record) {
        var confirmedGone = await ProcessReaper.ReapByRecordAsync(record, _logger, _time, _shutdownCts.Token);
        if (confirmedGone) {
            // Ledger-append the positive per-id
            // death evidence (from the TRUSTED record — its epoch + flow identity) BEFORE deleting the
            // source record. A crash between the two leaves a committed entry + leftover record; the next
            // boot's OrphanReaper record pass re-derives it and Upsert (idempotent on the source-stable
            // (AgentId, OldEpoch) key) collapses onto the committed entry, then completes the delete.
            _resolvedLedger?.Upsert(record.AgentId, record.DaemonEpoch, record.FlowRunId, record.FlowRole);
            _pidRecords?.Delete(record.AgentId); // delete ONLY on confirmed death
        }

        return confirmedGone;
    }

    /// <summary>Run the startup orphan reap once — called by DaemonRunner
    /// at boot under the daemon lock (next to WorktreeManager.CleanupOrphanedAsync), and re-run on each
    /// heartbeat tick. SINGLE-FLIGHT: if a prior sweep is still running (a long /proc scan + sequential
    /// TERM graces can outlast the 30s heartbeat, and the ctor-started heartbeat can overlap the boot
    /// call), this tick is skipped rather than piling on. Best-effort: a reaper fault is logged and
    /// swallowed, never faulting the caller.</summary>
    internal async Task ReapOrphansOnceAsync(CancellationToken ct = default) {
        if (_orphanReaper is null) return;
        if (Interlocked.CompareExchange(ref _orphanSweepRunning, 1, 0) != 0) return; // a sweep is already in flight

        try {
            await _orphanReaper.ReapOnceAsync(ct);
            await ResumeUnblockedPredecessorsAsync();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { _logger.LogWarning(ex, "OrphanReaper sweep faulted — continuing"); }
        finally { Interlocked.Exchange(ref _orphanSweepRunning, 0); }
    }

    /// <summary>Retry the kill-quarantine once — SINGLE-FLIGHT, mirroring
    /// <see cref="ReapOrphansOnceAsync"/>, so a slow retry (each entry a ~5s TERM grace) can't overlap the
    /// next heartbeat tick. Skipped when empty or already running.</summary>
    async Task RetryQuarantineOnceAsync(CancellationToken ct) {
        if (_quarantine is not { Count: > 0 }) return;
        if (Interlocked.CompareExchange(ref _quarantineSweepRunning, 1, 0) != 0) return;

        try {
            // Delete the durable PID record of every agent whose death the retry CONFIRMED — teardown
            // retained it (with the current epoch) while the child was quarantined, so without this it
            // would be skipped by the orphan sweep and leak until the next daemon restart.
            //
            // For each drained (confirmed-dead)
            // entry, ledger-append its positive per-id death evidence BEFORE deleting the record. The
            // shipped _quarantine is current-incarnation only, so its entries carry the CURRENT epoch —
            // emit (AgentId, _daemonEpoch, flow…). That same-epoch id is harmless per outbox idempotency
            // (prior-epoch proofs come from the record pass + marker scan) and gives the server id-level
            // absence proof. Append-before-delete: a crash between the two leaves a committed entry + the
            // retained record (its DaemonEpoch == _daemonEpoch), which the next boot's OrphanReaper record
            // pass reconciles on the source-stable (AgentId, OldEpoch) key (single emit) then deletes.
            foreach (var e in await _quarantine.RetryAllAsync(ct)) {
                _resolvedLedger?.Upsert(e.AgentId, _daemonEpoch, e.FlowRunId, e.FlowRole);
                DeletePidRecord(e.AgentId);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { _logger.LogWarning(ex, "quarantine retry sweep faulted — continuing"); }
        finally { Interlocked.Exchange(ref _quarantineSweepRunning, 0); }
    }

    /// <summary>Round-dispatch grace: the per-daemon ordering section for status-report build+send.
    ///
    /// <para><b>Invariant.</b> Wire content must be non-decreasing in per-agent
    /// <see cref="AgentActivityClock.ActivitySeq"/> — the server's flow-participant fold treats ANY
    /// regression as permanent corruption (latches "regressed", disables that agent's liveness
    /// supervision for good). <see cref="BuildStatusReport"/> runs inside this section, and the hub-send
    /// is INVOKED inside it too, so invocation order — and with it SignalR's per-connection wire order
    /// — is fixed by acquisition order regardless of how long any one send takes to finish (see
    /// <see cref="SendDaemonStatusReportOnceAsync"/>'s bounded wait).</para>
    ///
    /// <para><b>Rule.</b> EVERY status-report emission site MUST route through
    /// <see cref="SendDaemonStatusReportOnceAsync"/>; a direct <c>_server.DaemonStatusReportAsync</c>
    /// call bypasses the ordering and can regress the fold.</para>
    ///
    /// <para><b>Lock order.</b> ordering → clock (via <see cref="BuildStatusReport"/>). MUST NEVER be
    /// acquired while a per-agent <see cref="AgentInstance.BorrowedSnapshotGate"/> is held —
    /// <see cref="DeliverInputAsync"/> offloads its emission for exactly this reason.</para>
    ///
    /// <para>Never disposed: emissions are fire-and-forget, so a waiter parked here during teardown
    /// must not fault on an <see cref="ObjectDisposedException"/> nobody observes.</para>
    ///
    /// See docs/superpowers/specs/2026-08-10-ai1842-round-dispatch-grace-design.md (kcap-server) for
    /// rationale.</summary>
    readonly SemaphoreSlim _statusReportOrderingGate = new(1, 1);

    /// <summary>Bound on <see cref="SendDaemonStatusReportOnceAsync"/>'s in-gate wait for the hub send
    /// to complete. A parked send (dead/degraded connection) must not hold every other emission behind
    /// it forever; see that method for why releasing the WAIT here is safe. Settable so tests don't
    /// wait the real 30s.</summary>
    internal TimeSpan StatusReportSendTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Build + send one status report, one-way, swallowing errors (an old
    /// server has no handler). Snapshot build AND the send's INVOCATION happen inside
    /// <see cref="_statusReportOrderingGate"/> — see that field for the ordering invariant. The WAIT for
    /// completion is bounded by <see cref="StatusReportSendTimeout"/> and released on timeout without
    /// waiting further: invocation order, not completion order, is what the invariant needs, so
    /// dropping the wait here is safe while dropping the invocation itself out from under the gate
    /// would not be.</summary>
    internal async Task SendDaemonStatusReportOnceAsync(string? echoNonce = null) {
        // Surface 3: refresh the machine inventory before building the report. Cheap and self-throttled
        // (recomputes at most once per 6h); the first send is the effective startup evaluation.
        RefreshHarnessInventoryIfStale();

        try {
            await _statusReportOrderingGate.WaitAsync(_shutdownCts.Token);
        } catch (OperationCanceledException) {
            return; // shutdown must not strand a waiter behind a gate nobody will release
        }

        try {
            // BuildStatusReport() is evaluated INSIDE the section, not passed in from outside it —
            // a snapshot captured before acquisition is exactly the stale content the section exists
            // to keep off the wire. The invocation itself is inside this try too (not just the await):
            // a double that throws synchronously instead of returning a faulted Task must be swallowed
            // the same as an awaited failure.
            Task? send = null;
            try {
                send = _server.DaemonStatusReportAsync(BuildStatusReport(echoNonce));
                await send.WaitAsync(StatusReportSendTimeout, _time, _shutdownCts.Token);
            } catch (TimeoutException) {
                // The invocation already happened under the gate (see the gate's own doc), so wire
                // FIFO on this single connection still holds even though we stop waiting here.
                LogStatusReportSendTimedOut(StatusReportSendTimeout.TotalSeconds);
                ObserveAbandonedStatusReportSend(send!);
            } catch (Exception ex) {
                _logger.LogDebug(ex, "DaemonStatusReport send failed — ignoring");
            }
        } finally {
            _statusReportOrderingGate.Release();
        }

        // Settlement lost-ack redelivery: after advertising the watermarks, re-deliver any UNRETIRED terminal acks — a lost
        // ack in a reconnect window is re-elicited here instead of waiting for the server to retransmit
        // the whole command (the server tolerates the duplicate). No-op when nothing is
        // unretired; sends are contained + one-way, so this can never fault the report path. This covers
        // the periodic tick, the server's on-request report, and the activity-triggered report — every
        // status-report moment is also a re-sync moment. A validated AckProcessedPrefix stops the re-sends.
        // Runs OUTSIDE the ordering section above: it re-sends acks, not the report, so serializing it
        // would only extend the section's hold without ordering anything the server folds by seq.
        //
        // The delivered-input report is a FOURTH trigger, so it also re-drives this sweep at input rate
        // rather than at the 60s cadence. Benign in both directions: the unretired set is normally empty
        // (so this is a no-op), and a duplicate ack is explicitly tolerated by the server — the same
        // tolerance the on-request trigger relies on.
        Processor?.RedeliverUnretiredProcessedAcks();
    }

    /// <summary>Observes an abandoned status-report send (see
    /// <see cref="SendDaemonStatusReportOnceAsync"/>) so its eventual completion — or fault, once it
    /// finally lands or the connection reclaims it — is not an unobserved task exception.</summary>
    void ObserveAbandonedStatusReportSend(Task send) =>
        _ = send.ContinueWith(
            t => LogStatusReportSendFailedInBackground(t.Exception!.GetBaseException()),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    /// <summary>The out-of-cycle report fired on a launch-stage transition, wired in
    /// <see cref="CreateActivityClock"/>. Shares <see cref="SendDaemonStatusReportOnceAsync"/>'s
    /// swallow-on-failure behavior — a failed send must never fail a launch. Returns the Task so a
    /// test can await it; the clock callback fires it fire-and-forget.</summary>
    internal Task SendStatusReportNowAsync() => SendDaemonStatusReportOnceAsync();

    async Task RunDaemonStatusReportLoopAsync(CancellationToken ct) {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60), _time);
        while (await timer.WaitForNextTickAsync(ct)) {
            try { await SendDaemonStatusReportOnceAsync(); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { _logger.LogWarning(ex, "DaemonStatusReport loop tick faulted — continuing"); }
        }
    }

    /// <summary>One <see cref="LiveAgentInfo"/> per currently-live (Starting or
    /// Running), non-private agent, carrying its kind + flow identity. Mirrors the
    /// <see cref="ServerConnection.GetLiveAgentIds"/> filter (private-local agents excluded).
    ///
    /// <para>Also carries the agent's activity attestation.
    /// <c>ActivitySeq</c>/<c>IdleForMs</c>/<c>TurnInFlight</c> go unconditionally; <c>LaunchStage</c>
    /// ONLY while <c>Status == "Starting"</c> — the clock also clears its own stage, but this gate is
    /// the contractual guarantee rather than an accident of when that runs.</para>
    ///
    /// <para>ALSO reports every in-flight launch not yet published (<see cref="TrackPendingLaunch"/>).
    /// Without that arm the stage-evidence lane is INERT: the ACP handshake runs entirely inside
    /// <c>runtimeFactory.StartAsync</c>, which returns before the <c>AgentInstance</c> exists, so a
    /// stage-triggered report would describe an <c>_agents</c> map that never contained the agent
    /// being staged.</para>
    ///
    /// <para>A pending entry is emitted only when <c>_agents</c> does not already hold its id, checked
    /// AFTER the published entries are materialized. That ordering makes a racing publish cost at most
    /// a one-cycle OMISSION (benign — no server consumer infers absence from an omission) rather than
    /// a DUPLICATE id, which would double-count against the server's capacity tally.</para></summary>
    internal IReadOnlyList<LiveAgentInfo> BuildLiveAgents() {
        var live = _agents.Values
            .Where(a => a.Status is "Starting" or "Running" && !a.IsServerSilent)
            .Select(a => new LiveAgentInfo(
                a.Id, a.Kind.ToString(), a.CreatedAt, a.FlowRunId, a.FlowRole,
                ActivitySeq:  a.ActivityClock.ActivitySeq,
                IdleForMs:    a.ActivityClock.IdleForMs,
                TurnInFlight: a.ActivityClock.TurnInFlight,
                LaunchStage:  a.Status == "Starting" ? a.ActivityClock.LaunchStage : null,
                AccountDirectory: a.Account?.Directory,
                AccountId:        a.Account?.AccountId,
                AccountLabel:     CurrentAccountLabel(a.Account?.AccountId, a.Account?.Label)))
            .ToList();

        foreach (var p in _pendingLaunches.Values) {
            if (_agents.ContainsKey(p.Id)) continue; // published — the real entry above is authoritative

            live.Add(new LiveAgentInfo(
                p.Id, p.Kind.ToString(), p.CreatedAt, p.FlowRunId, p.FlowRole,
                ActivitySeq:  p.ActivityClock.ActivitySeq,
                IdleForMs:    p.ActivityClock.IdleForMs,
                TurnInFlight: p.ActivityClock.TurnInFlight,
                // A pending launch IS "Starting" by definition — there is no other status it can hold —
                // so the Status gate above is satisfied unconditionally here.
                LaunchStage:  p.ActivityClock.LaunchStage,
                AccountDirectory: p.Account?.Directory,
                AccountId:        p.Account?.AccountId,
                AccountLabel:     CurrentAccountLabel(p.Account?.AccountId, p.Account?.Label)));
        }

        foreach (var attached in _attachments?.Live ?? [])
            live.Add(new LiveAgentInfo(attached.AgentId, nameof(LaunchKind.Default), attached.AttachedAt));

        return live;
    }

    /// <summary>An in-flight launch: the runtime is starting (for an ACP vendor, the whole handshake)
    /// but no <see cref="AgentInstance"/> exists yet. Carries the SAME <see cref="AgentActivityClock"/>
    /// instance the eventual <c>AgentInstance</c> will own, so a stage stamped during the handshake is
    /// readable through this record the instant it is stamped.</summary>
    internal sealed record PendingLaunch(
        string             Id,
        LaunchKind         Kind,
        DateTime           CreatedAt,
        string?            FlowRunId,
        string?            FlowRole,
        AgentActivityClock ActivityClock,
        string?            Vendor,
        string?            RepoPath,
        string?            Title,
        ResolvedAccount?   Account,
        string?            KcapSessionId = null);

    readonly ConcurrentDictionary<string, PendingLaunch> _pendingLaunches = new(StringComparer.Ordinal);

    /// <summary>LaunchFailed reason for a launch the owner stopped before its agent registered.</summary>
    internal const string LaunchCancelledReason = "launch_cancelled";

    /// <summary>A server launch from submission until it settles, so a local stop can cancel it while it
    /// is queued or starting, before its agent exists.</summary>
    internal sealed class CancellableLaunch : IDisposable {
        readonly CancellationTokenSource _cts = new();
        readonly TaskCompletionSource    _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Action? _remove;
        int     _started;
        int     _handoff;

        internal CancellableLaunch(LaunchKind kind, Action remove) {
            Kind    = kind;
            _remove = remove;
        }

        public LaunchKind        Kind        { get; }
        public CancellationToken Token       => _cts.Token;
        public bool              IsCancelled => _cts.IsCancellationRequested;
        public Task              Settled     => _settled.Task;

        /// <summary>The agent this launch published, if it got that far.</summary>
        public AgentInstance?    Published   { get; set; }

        public void Cancel() {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { /* already settled */ }
        }

        /// <summary>The lane reaches the launch. False when it was cancelled first. Ordered against
        /// <see cref="HasStarted"/> read after <see cref="Cancel"/>, so a launch the stopper sees unstarted
        /// always sees the cancel.</summary>
        public bool TryStart() {
            Interlocked.Exchange(ref _started, 1);
            return !IsCancelled;
        }

        public bool HasStarted => Interlocked.CompareExchange(ref _started, 0, 0) == 1;

        /// <summary>The stopper stops waiting. True when the launch had not settled: it then stops any agent
        /// it publishes itself.</summary>
        public bool Abandon() => Interlocked.Exchange(ref _handoff, 1) == 0;

        /// <summary>The launch settles. True when its stopper had already stopped waiting.</summary>
        public bool SettleAbandoned() => Interlocked.Exchange(ref _handoff, 1) == 1;

        public void Dispose() {
            Interlocked.Exchange(ref _remove, null)?.Invoke();
            Interlocked.Exchange(ref _handoff, 1);
            _settled.TrySetResult();
            _cts.Dispose();
        }
    }

    readonly Dictionary<string, List<CancellableLaunch>> _cancellableLaunches = new(StringComparer.Ordinal);

    CancellableLaunch TrackCancellableLaunch(string agentId, LaunchKind kind) {
        CancellableLaunch? launch = null;
        launch = new CancellableLaunch(kind, () => {
            lock (_cancellableLaunches) {
                if (!_cancellableLaunches.TryGetValue(agentId, out var list)) return;
                list.Remove(launch!);
                if (list.Count == 0) _cancellableLaunches.Remove(agentId);
            }
        });
        lock (_cancellableLaunches) {
            if (!_cancellableLaunches.TryGetValue(agentId, out var list)) _cancellableLaunches[agentId] = list = [];
            list.Add(launch);
        }

        return launch;
    }

    CancellableLaunch[] CancellableLaunchesFor(string agentId) {
        lock (_cancellableLaunches) return _cancellableLaunches.TryGetValue(agentId, out var list) ? [.. list] : [];
    }

    /// <summary>Registers an in-flight launch so <see cref="BuildLiveAgents"/> can describe it during
    /// the handshake, returning a scope that removes it again. <c>using</c>-scoped rather than a
    /// hand-written call per exit — that is what makes no-leak structural across success, coded
    /// failure, cleanup-and-return and a thrown handshake. Removal after <see cref="PublishAgent"/>
    /// leaves no window: <see cref="BuildLiveAgents"/> suppresses a pending entry already in
    /// <c>_agents</c>.</summary>
    internal IDisposable TrackPendingLaunch(
            string agentId, LaunchKind kind, string? flowRunId, string? flowRole, AgentActivityClock clock,
            string? vendor = null, string? repoPath = null, string? title = null, DateTime? createdAt = null,
            ResolvedAccount? account = null, string? kcapSessionId = null) {
        lock (_membership) {
            _pendingLaunches[agentId] = new PendingLaunch(
                agentId, kind, createdAt ?? _time.GetUtcNow().UtcDateTime, flowRunId, flowRole, clock, vendor, repoPath, title, account,
                kcapSessionId);
        }
        _statusNotifier.Pulse();

        return new PendingLaunchScope(this, agentId);
    }

    sealed class PendingLaunchScope(AgentOrchestrator owner, string agentId) : IDisposable {
        public void Dispose() {
            bool removed;
            lock (owner._membership) removed = owner._pendingLaunches.TryRemove(agentId, out _);
            if (removed) owner._statusNotifier.Pulse();
        }
    }

    /// <summary>One activity clock per launch, wired so a genuine
    /// <see cref="AgentActivityClock.SetLaunchStage"/> transition fires
    /// <see cref="SendStatusReportNowAsync"/>. EVERY launch path must route through here — a path that
    /// builds its own clock silently loses the stage-report wiring. Shared with
    /// <see cref="SeedAgentForTest"/> so tests exercise the same wiring, never a test-only hookup.</summary>
    AgentActivityClock CreateActivityClock(ulong initialSeq = 1, ulong priorAgeMs = 0) {
        AgentActivityClock? clock = null;

        return clock = new(_time, initialSeq, priorAgeMs) {
            OnLaunchStageChanged   = () => { _statusNotifier.Pulse(); _ = SendStatusReportNowAsync(); },
            OnTurnEnded            = () => _ = SendStatusReportNowAsync(),
            // The flag rides the local status payload; the clock already holds the new value when
            // this fires, so the pulse's snapshot reads it (mutation first, pulse second).
            OnAwaitingInputChanged = _ => {
                _statusNotifier.Pulse();
                RescheduleQuietTurn();
                PersistWaitingSoon(clock!);
            },
            OnTurnAttestedChanged  = _statusNotifier.Pulse,
            OnSubagentsSettledChanged = () => PersistWaitingSoon(clock!),
        };
    }

    /// <summary>Test-only seam — insert a minimal <see cref="AgentInstance"/> (Noop
    /// PTY runtime, no real process/worktree) so unit tests can exercise <see cref="BuildLiveAgents"/>
    /// / status-report / reviewer-TTL logic without a live launch. Never called in production.</summary>
    internal AgentInstance SeedAgentForTest(
            string id, LaunchKind kind = LaunchKind.Default, string status = "Running",
            string? flowRunId = null, string? flowRole = null,
            DateTime? createdAt = null, DateTime? lastOutputAt = null, bool isPrivate = false,
            IPtyProcess? pty = null, string? startIdentity = null, string? requester = null,
            string? requesterDisplay = null, string? model = "default", int? inactivityBoundSeconds = null,
            string? prompt = null,
            // A test that needs to control the agent's monotonic age/idle constructs its own
            // AgentActivityClock over a FakeTimeProvider and passes it here — the same wiring
            // CreateActivityClock() gives a real launch, with a controllable time source.
            AgentActivityClock? activityClock = null,
            WorktreeInfo? worktree = null, WorkLocation work = WorkLocation.OwnedWorktree,
            string vendor = "codex",
            string? borrowedSnapshotSource = null,
            bool bridgedSinceStart = false,
            IHostedAgentRuntime? runtime = null, string? kcapSessionId = null) {
        var agent = new AgentInstance(
            id, prompt, model, null, "/repo", vendor,
            runtime ?? new PtyHostedAgentRuntime(vendor, pty ?? NoopPtyProcess.Instance, _time),
            worktree ?? new WorktreeInfo("/repo", "b", "/repo"),
            new CancellationTokenSource()) {
            Kind = kind, FlowRunId = flowRunId, FlowRole = flowRole, IsPrivate = isPrivate,
            CreatedAt = createdAt ?? _time.GetUtcNow().UtcDateTime,
            LastOutputAt = _time.GetUtcNow().UtcDateTime, StartIdentity = startIdentity,
            RequesterUserId = requester,
            RequesterDisplay = requesterDisplay,
            InactivityBoundSeconds = inactivityBoundSeconds,
            ActivityClock = activityClock ?? CreateActivityClock(),
            Work = work,
            BorrowedSnapshotSource = borrowedSnapshotSource,
            BridgedSinceStart = bridgedSinceStart, KcapSessionId = kcapSessionId
        };
        agent.Status = status;
        if (lastOutputAt is { } lo) agent.LastOutputAt = lo;
        PublishAgent(agent);
        return agent;
    }

    /// <summary>Route a launch. A fully-Seq'd command
    /// (Epoch + Seq + CommandId ALL present) goes through the processor's serial lane — accepted exactly-in-order,
    /// SUBMITTED (not executed) synchronously on this call, and eventually turned into a terminal
    /// CommandAck/CommandRejected from the <see cref="CommandOutcome"/> the core returns. An un-Seq'd command
    /// (NONE of the three — old server) runs the legacy unsequenced lane directly — inline-awaited, unchanged —
    /// and never advances the watermark. Anything in between (a PARTIAL tuple, or the processor somehow
    /// missing) is a malformed sequenced command and FAILS CLOSED with a LaunchFailed — never the legacy lane,
    /// whose retry could be re-accepted on the sequenced lane and double-create the generation.
    ///
    /// <para>NO handler awaits launch or stop EXECUTION any more. A sequenced
    /// command's ACCEPTANCE is still decided synchronously on the pump
    /// (<see cref="SequencedCommandProcessor.SubmitAsync"/> resolves accept/reject under lock before
    /// returning, so acceptance ordering still depends only on pump serialization), but the returned
    /// execution-completion task is handed to <see cref="ObserveDetachedExecution"/> — fault logging only.
    /// Terminal CommandAck/CommandRejected emission was always the lane's own duty, unaffected by whether
    /// anyone awaits that task. An un-sequenced launch is committed onto the SAME lane, so a consent prompt
    /// inside one launch delays subsequent launch/stop EXECUTIONS exactly as the shipped pump serialized
    /// them — relocated off the pump, never refused for its format.</para></summary>
    async Task HandleLaunchAgent(LaunchAgentCommand cmd) {
        if (ShutdownAnnounced) {
            await _server.LaunchFailedAsync(cmd.AgentId, ShutdownRefusedLaunchReason);
            return;
        }

        var anySeq = cmd.Epoch is not null || cmd.Seq is not null || cmd.CommandId is not null;
        var launch = TrackCancellableLaunch(cmd.AgentId, cmd.Kind);

        if (!anySeq) {
            await DispatchUnsequencedLaunchAsync(cmd, launch);
            return;
        }

        // A capable server sends ALL of
        // Epoch/Seq/CommandId. Anything less (a partial tuple, or the processor somehow missing) is a
        // malformed sequenced command and must FAIL CLOSED — never the unwatermarked un-sequenced route,
        // whose retry could be re-accepted on the sequenced lane and double-create the generation
        // (at-most-once-per-generation).
        if (Processor is { } proc && cmd is { Epoch: { } epoch, Seq: { } seq, CommandId: { } cmdId }) {
            var execution = proc.SubmitAsync(
                new SequencedItem(SequencedKind.Launch, epoch, seq, cmdId, cmd.AgentId),
                () => HandleLaunchAgentCore(cmd, launch));
            _ = ObserveDetachedExecution(execution, cmd.AgentId, launch);
            return;
        }

        launch.Dispose();
        await _server.LaunchFailedAsync(cmd.AgentId, "Malformed sequenced launch: partial Epoch/Seq/CommandId");
    }

    /// <summary>An un-sequenced (no Epoch/Seq/CommandId) launch — the shape EVERY ordinary dashboard,
    /// hosted-agent and PR-review launch has, since the sequenced tuple rides only the review-flow
    /// settlement lane. It is committed onto the same serial lane as sequenced traffic so arrival
    /// order holds across formats, and the pump is free the instant the commit returns.</summary>
    async Task DispatchUnsequencedLaunchAsync(LaunchAgentCommand cmd, CancellableLaunch launch) {
        var proc = SnapshotProcessorReservingInlineSlot();

        if (proc is null) {
            // Pre-settlement server (no processor published): the SHIPPED inline await, unchanged. The
            // inline await IS the backpressure — no queue exists — and no sequenced traffic can exist
            // against such a server, so the single execution domain is trivially preserved. One accepted,
            // narrow cost carried from the consent deadline-discipline change: a shutdown/teardown
            // cancellation racing this await propagates an uncaught OperationCanceledException out of
            // HandleLaunchAgentCore, which ServerConnection.SafeInvoke logs and swallows — so no
            // LaunchFailed reaches the server for a launch torn down mid-prompt by shutdown. That is
            // shutdown-only and the server's own reconciliation lanes are the backstop; do NOT re-add one.
            try { await HandleLaunchAgentCore(cmd, launch); }
            finally { ReleaseInlineSlot(); }
            return;
        }

        // Committed -> the lane owns execution AND fault containment (no handler-side continuation).
        // Coalesced/DroppedUnknownTarget are stop-only outcomes: launches never coalesce and are never
        // admission-checked (a launch CREATES its target).
        var outcome = proc.SubmitUnsequenced(new UnsequencedItem(
            UnsequencedKind.Launch, cmd.AgentId, UnsequencedLaunchPayloadKey, () => HandleLaunchAgentCore(cmd, launch)));

        if (outcome is not SubmitOutcome.Refused) return;

        launch.Dispose();

        // Refused == the lane stopped accepting, i.e. daemon shutdown. The CALLER owns the consequence, and
        // its own send failure is swallowed: the daemon is exiting, nothing here can act on it, and this
        // notification must never be able to fault the pump.
        try { await _server.LaunchFailedAsync(cmd.AgentId, ShutdownRefusedLaunchReason); }
        catch (Exception ex) { LogRefusedLaunchNotifyFailed(ex, cmd.AgentId); }
    }

    /// <summary>The only job of this continuation is to observe/log a fault on a detached sequenced
    /// execution task so it never becomes an unobserved task exception. It must NEVER convert the fault into
    /// any answer of its own — that is <see cref="SequencedCommandProcessor.RunLaneAsync"/>'s job, via its
    /// own per-item catch, which already classifies an execution fault (including an
    /// <see cref="OperationCanceledException"/> from a torn-down consent prompt — the sequenced lane's
    /// "lane failure" settlement) as <see cref="CommandOutcomeKind.InternalError"/> plus a terminal
    /// <see cref="CommandRejected"/>. In normal operation this task completes successfully — RunLaneAsync's
    /// own finally always resolves it — so reaching the catch below is itself a defensive, not expected,
    /// path.</summary>
    async Task ObserveDetachedExecution(Task execution, string agentId, CancellableLaunch? launch = null) {
        try { await execution; }
        catch (Exception ex) { LogDetachedCommandFault(ex, agentId); }
        finally { launch?.Dispose(); }
    }

    /// <summary>The daemon's rename fence; every new agent admits through it.</summary>
    internal AdmissionFence Admission => _admission;

    /// <summary>Admits a server launch through the rename fence; a fenced daemon fails it as a semantic
    /// rejection, so the server does not read it as a transient full daemon.</summary>
    async Task<CommandOutcome> HandleLaunchAgentCore(LaunchAgentCommand cmd, CancellableLaunch launch) {
        using var settle    = launch;
        using var admission = _admission.TryAdmit();
        if (admission is null) {
            _logger.LogWarning("Launch {AgentId} refused: the daemon is being renamed", cmd.AgentId);
            await _server.LaunchFailedAsync(cmd.AgentId, $"{AdmissionFenceWire.RetiringReasonPrefix}: this daemon is being renamed");

            return new CommandOutcome(CommandOutcomeKind.LaunchRejected, cmd.AgentId, RejectReason: CommandRejectedReason.Semantic);
        }

        using var hold = BeginLaunchHold();

        try {
            if (launch.TryStart()) {
                var outcome = await HandleAdmittedLaunchAsync(cmd, hold, launch.Token, agent => launch.Published = agent);
                // Cancelled past its last cancellation point, with no stopper left waiting to stop what it
                // published: that instance only, never another the id has come to hold since.
                if (launch.SettleAbandoned() && launch.Published is { } published
                    && ReferenceEquals(_agents.GetValueOrDefault(cmd.AgentId), published)) {
                    published.StopDetail ??= "launch_abandoned";
                    _ = StopAgentCoreAsync(published);
                }

                return outcome;
            }
        } catch (OperationCanceledException) when (launch.IsCancelled && !_shutdownCts.IsCancellationRequested) {
            // Cancelled before the launch body reached its own cleanup (the consent prompt).
        }

        await _server.LaunchFailedAsync(cmd.AgentId, LaunchCancelledReason);

        return new CommandOutcome(CommandOutcomeKind.LaunchRejected, cmd.AgentId, RejectReason: CommandRejectedReason.Semantic);
    }

    /// <summary>The account a launch runs under. A vendor without a default directory has no accounts:
    /// a launch without an id carries none, and one naming an id is refused.</summary>
    internal AccountResolutionOutcome ResolveAccount(string vendorToken, string? accountId) =>
        ResolveAccount(vendorToken, accountId, resumed: null);

    /// <summary>A resume resolves the account its ledger entry <paramref name="resumed"/> recorded, and
    /// ignores <paramref name="accountId"/>.</summary>
    AccountResolutionOutcome ResolveAccount(string vendorToken, string? accountId, ResumeLaunchDescriptor? resumed) {
        if (HarnessId.From(vendorToken) is not { } vendor || !_config.DefaultDirectories.TryGetValue(vendor, out var defaultDirectory)) {
            return resumed is null && !string.IsNullOrEmpty(accountId)
                ? new AccountResolutionOutcome(null, $"{AccountResolution.Unavailable}: {vendorToken} has no accounts")
                : new AccountResolutionOutcome(null, null);
        }

        var registry = _config.Accounts?.TryLoad();

        return resumed is null
            ? AccountResolution.Resolve(registry, vendor, accountId, defaultDirectory)
            : AccountResolution.ResolveForResume(registry, vendor, resumed.AccountId, resumed.AccountDirectory, defaultDirectory);
    }

    static bool StillResolvesToItself(string path) =>
        CanonicalPath.TryResolve(path, out var now) && string.Equals(now, path, StringComparison.Ordinal);

    async Task<bool> RepoAllowedAsync(string repoPath, ResumeLaunch? resume) {
        if (resume is not { Work: WorkLocation.InPlace }) return _config.IsRepoAllowed(repoPath);

        var authorized = await new BorrowAuthorizer(_config).AuthorizeBorrowAsync(repoPath);

        return authorized.Allowed && authorized.CanonicalCwd == repoPath;
    }

    /// <summary>The server's start title, or — from a server that sends none — one derived from the prompt, or
    /// for a hand-off with no text, one naming its source.</summary>
    internal static AgentStartTitle? StartTitleOf(LaunchAgentCommand cmd) =>
        !string.IsNullOrWhiteSpace(cmd.Title)
            ? new AgentStartTitle(cmd.Title.Trim(), cmd.TitleDerived)
            : AgentStartTitle.FromPrompt(cmd.Prompt) ?? (cmd.Handoff?.Source is { } source ? HandoffStartTitle(source) : null);

    /// <summary>The launch body. Its outcome drives the sequenced lane: a pre-flight rejection is
    /// <c>LaunchRejected</c> (capacity as <c>daemon_capacity</c>, every other validation as
    /// <c>semantic</c>) alongside its LaunchFailed; an account refusal, or a spawn or registration failure
    /// that was cleaned up, is <c>launch_failed_cleaned</c>; a registered agent is <c>launch_executed</c>.</summary>
    async Task<CommandOutcome> HandleAdmittedLaunchAsync(
            LaunchAgentCommand cmd, LaunchHold hold, CancellationToken cancel = default, Action<AgentInstance>? onPublished = null) {
        if (cmd.ResumeInPlace is not { } inPlace) return await HandleAdmittedLaunchAsync(cmd, hold, null, cancel, onPublished);

        // Held from arrival: the server took the lease before sending, and consent can take minutes.
        await using var lease = KeepSourceLease(inPlace.ReservationToken, inPlace.SourceSessionId);

        return await HandleAdmittedLaunchAsync(cmd, hold, (inPlace, lease), cancel, onPublished);
    }

    async Task<CommandOutcome> HandleAdmittedLaunchAsync(
            LaunchAgentCommand cmd, LaunchHold hold, (ResumeInPlaceLaunch Launch, SourceLeaseKeeper Lease)? inPlace, CancellationToken cancel,
            Action<AgentInstance>? onPublished) {
        var agentId = cmd.AgentId;

        // A caller-selected ACP permission preset is a pure, side-effect-free rejection (wrong-vendor /
        // non-interactive / borrowed / unknown token), validated BEFORE the consent gate: an ineligible
        // preset must fail the launch WITHOUT first prompting the owner or holding the serialized command
        // lane for the consent timeout on a launch that can never proceed.
        if (AcpPermissionPresetPolicy.RejectionReason(cmd) is { } presetRejection) {
            await _server.LaunchFailedAsync(cmd.AgentId, presetRejection);

            return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
        }

        // Before consent for the same reason as the preset guard above.
        if (ClaudePermissionModePolicy.RejectionReason(cmd) is { } modeRejection) {
            await _server.LaunchFailedAsync(cmd.AgentId, modeRejection);

            return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
        }

        // Before consent for the same reason as the preset guard above.
        if (HandoffLaunchRefusal(cmd, resuming: false) is { } handoffRefusal) {
            await _server.LaunchFailedAsync(cmd.AgentId, handoffRefusal);

            return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
        }

        if (inPlace is { } refused && await InPlaceLaunchRefusalAsync(cmd, refused.Launch) is { } inPlaceRefusal) {
            LogInPlaceResumeFailed(cmd.AgentId, refused.Launch.SourceSessionId, inPlaceRefusal);
            await _server.LaunchFailedAsync(cmd.AgentId, inPlaceRefusal);

            return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
        }

        // Consent judges where a resume will run, not the path recorded for it, which may be a symlink. A resume into a
        // group's held tree is judged by its repository, as every launch into that tree is.
        var consentPath = cmd.RepoPath;
        if (inPlace is { } resolving && cmd.SharedWorkspace is null) {
            if ((await new BorrowAuthorizer(_config).AuthorizeBorrowAsync(resolving.Launch.Directory)).CanonicalCwd is not { } canonical) {
                await _server.LaunchFailedAsync(cmd.AgentId, ResumeInPlaceRefusals.DirectoryNotAllowed);

                return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
            }

            consentPath = canonical;
        }

        // Owner consent gate. Server-driven launches only — the local 0600 socket path
        // (HandleLocalSpawnAsync) is the owner's by construction and never consults this.
        // NOTE: in prompt mode this can hold the sequenced slot up to PromptTimeoutSeconds (≤300s,
        // default 45s ≤ the server's 60s launch-admission patience); commands queued behind it wait
        // — and, because SignalR dispatches server→client invocations sequentially, other server-relayed
        // messages to this daemon queue behind the prompt for the same window.
        var consentInput = new LaunchConsentInput(
            cmd.RequesterUserId, cmd.RequesterIsOwner ?? false,
            LaunchConsentEngine.KindToken(cmd.Kind), consentPath, cmd.Vendor, cmd.RequesterDisplay);
        CancellationTokenSource? consentCts = null;
        LaunchConsentOutcome consent;
        try {
            consentCts = cancel.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, cancel) : null;
            consent    = await _consentGate.DecideAsync(cmd.AgentId, consentInput, consentCts?.Token ?? _shutdownCts.Token);
        } finally {
            consentCts?.Dispose();
        }
        cancel.ThrowIfCancellationRequested();
        if (!consent.Allowed) {
            _logger.LogWarning("Launch {AgentId} denied by consent policy ({Source})", cmd.AgentId, consent.Source);
            await _server.LaunchFailedAsync(cmd.AgentId,
                $"{LaunchConsentGate.DeniedReasonPrefix}: {consent.Detail}");

            return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
        }

        return inPlace is { } resuming
            ? await LaunchInPlaceAsync(cmd, resuming.Launch, resuming.Lease, consentPath!, consent, hold, cancel, onPublished)
            : await LaunchAdmittedAsync(cmd, consent, hold, cancel: cancel, onPublished: onPublished);
    }

    /// <summary>The admitted launch after its consent decision. A <paramref name="resume"/> relaunches a
    /// ledgered agent into its existing worktree; a failure before the agent publishes leaves both the
    /// worktree and the ledger entry in place for the fallback.</summary>
    async Task<CommandOutcome> LaunchAdmittedAsync(
            LaunchAgentCommand cmd, LaunchConsentOutcome consent, LaunchHold hold, ResumeLaunch? resume = null,
            CancellationToken cancel = default, Action<AgentInstance>? onPublished = null) {
        if (cmd.ResumeSessionId is "") cmd = cmd with { ResumeSessionId = null };
        var agentId       = cmd.AgentId;
        var isPrivate     = resume?.IsPrivate ?? false;
        var prompt        = cmd.Prompt;
        var startTitle    = StartTitleOf(cmd);
        var model         = cmd.Model;
        // A protocol-v3 explicit-reviewer-model launch pins the server-resolved LaunchModel VERBATIM.
        // Compute the effective model ONCE here so every site that records/reports the model this
        // launch REQUESTS — the launch log and the runtime start context — reads the same value.
        // (What the server sees registered is registeredModel below: for an ACP runtime the
        // handshake-confirmed model narrows this request; PTY runtimes register it as-is.)
        // Null block ⇒ legacy path, cmd.Model unchanged.
        // Explicitly string?, not var: ModelSelectionLaunchPolicy below clears this when the selected
        // runtime cannot apply a model, and "no model reported" must be representable in the type.
        string? effectiveModel = cmd.ExplicitReviewerModel?.LaunchModel ?? model;
        var effort        = cmd.Effort;
        // What the server sent is what it is told back and what the ledger records; every filesystem
        // operation reads sourceRepo, the resolved directory the allow-list check was run against.
        var repoPath      = cmd.RepoPath;
        var sourceRepo    = repoPath;
        var tools         = cmd.Tools;
        var attachmentIds = cmd.AttachmentIds;
        var isReview      = cmd.Kind == LaunchKind.Review;
        var isReviewFlow  = cmd.Kind == LaunchKind.ReviewFlow;

        // Guard for a null/blank vendor before the dictionary lookup: LaunchAgentCommand crosses
        // the SignalR boundary where the non-null annotation isn't enforced, and Dictionary
        // .TryGetValue(null) throws ArgumentNullException — which SafeInvoke would swallow, dropping
        // the launch with no LaunchFailed reaching the server.
        if (string.IsNullOrWhiteSpace(cmd.Vendor) || !_runtimeFactories.TryGetValue(cmd.Vendor, out var runtimeFactory)) {
            await LaunchFailedUnlessPrivateAsync(isPrivate, cmd.AgentId, $"Unknown vendor: {cmd.Vendor}");

            return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
        }

        if (HandoffLaunchRefusal(cmd, resume is not null) is { } handoffRefusal) {
            await LaunchFailedUnlessPrivateAsync(isPrivate, cmd.AgentId, handoffRefusal);

            return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
        }

        // fail an unattended (review-flow) launch fast when the selected vendor's
        // runtime can't run unattended — before creating a worktree, so there's nothing to
        // clean up. This guards every newly registered runtime through the same capability seam.
        if (UnattendedLaunchPolicy.RejectionReason(cmd.Vendor, runtimeFactory.SupportsUnattended, isReviewFlow) is { } unattendedRejection) {
            await LaunchFailedUnlessPrivateAsync(isPrivate, cmd.AgentId, unattendedRejection);

            return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
        }

        // A runtime that cannot APPLY a model must not REPORT one. effectiveModel above feeds both
        // RuntimeStartContext.Model (where a no-op selector discards it) and the AgentInstance the
        // server sees — so without this, such a vendor runs its default while the live model chip and
        // hosted_agent_started analytics both claim the requested model is live.
        var modelDisposition = ModelSelectionLaunchPolicy.Evaluate(
            effectiveModel, runtimeFactory.SupportsModelSelection, cmd.ExplicitReviewerModel is not null);

        string? droppedModelPick = null;

        if (modelDisposition != ModelSelectionDisposition.Honor) {
            // Non-null by construction: Evaluate returns Honor whenever the requested model is
            // null/blank, so reaching here means a model really was asked for. Captured before the
            // clear below so the diagnostics can name it.
            var unhonorableModel = effectiveModel!;

            if (modelDisposition == ModelSelectionDisposition.Reject) {
                await LaunchFailedUnlessPrivateAsync(isPrivate, cmd.AgentId,
                    ModelSelectionLaunchPolicy.RejectionReason(cmd.Vendor, unhonorableModel));

                return new CommandOutcome(
                    CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
            }

            LogModelSelectionUnsupported(cmd.Vendor, unhonorableModel);
            droppedModelPick = unhonorableModel;
            effectiveModel   = null;
        }

        if (isReviewFlow && cmd.Borrowed && !runtimeFactory.SupportsBorrowedReviewFlow) {
            await LaunchFailedUnlessPrivateAsync(isPrivate, cmd.AgentId,
                $"Borrowed review flows are not certified for '{cmd.Vendor}'; retry with an owned review worktree.");

            return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
        }

        // A PR review's posture assumes its own worktree; in the user's checkout it could approve writes there.
        if (isReview && cmd.Borrowed) {
            await LaunchFailedUnlessPrivateAsync(isPrivate, cmd.AgentId,
                "Borrowed PR reviews are not supported; retry with an owned review worktree.");

            return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
        }

        if (ScratchLaunchRejection(cmd) is { } scratchRejection) {
            await LaunchFailedUnlessPrivateAsync(isPrivate, cmd.AgentId, scratchRejection);

            return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
        }

        if (ContextSeeding.ForLaunch(cmd.Vendor, cmd.ContextSeed) is ContextSeedOutcome.Unavailable seedUnavailable) {
            await LaunchFailedUnlessPrivateAsync(isPrivate, cmd.AgentId, ContextSeeding.FailureReason(seedUnavailable));

            return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
        }

        if (cmd is { SharedWorkspace: not null, Borrowed: true }) {
            await LaunchFailedUnlessPrivateAsync(isPrivate, cmd.AgentId,
                $"{SharedWorkspaceLaunchFailureCodes.Borrowed}: a shared workspace launch runs in the held tree, never a borrowed one");

            return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
        }

        // A caller-selected Codex posture is validated here — before the repo checks and the worktree
        // creation below, so a rejection leaves nothing to clean up. Selection is only ever valid for
        // an interactive daemon-owned-worktree launch: a posture on a borrowed, review-flow or
        // PR-review launch would defeat a containment invariant, so it fails the launch outright
        // rather than being silently dropped or silently honoured.
        if (CodexPosturePolicy.RejectionReason(cmd) is { } postureRejection) {
            await LaunchFailedUnlessPrivateAsync(isPrivate, cmd.AgentId, postureRejection);

            return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
        }

        if (cmd.Posture is { } posture && !AgentPostureState.IsKnown(posture)) {
            await LaunchFailedUnlessPrivateAsync(isPrivate, cmd.AgentId, $"agent_posture_invalid: unknown posture '{posture}'");

            return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
        }

        if (CodexTransportDecision.ExpectedTransportRejection(cmd.Vendor, cmd.ExpectedRuntimeTransport) is { } transportRejection) {
            await LaunchFailedUnlessPrivateAsync(isPrivate, cmd.AgentId, transportRejection);

            return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
        }

        if (isReviewFlow && cmd.ReviewerCertification is { } certification) {
            var version = string.Equals(cmd.Vendor, "claude", StringComparison.Ordinal)
                ? DaemonRunner.ProbeCliVersionForLaunch(_harnesses.LaunchCommand(HarnessId.Claude, _config.ClaudePath))
                : null;
            var certificationCheck = EvaluateReviewerCertification(
                cmd.Vendor, version, _server.CurrentConnectionId, certification);
            if (!certificationCheck.Ok) {
                // Tell the caller first: the refresh below re-runs the registration probe (three 10s
                // attempts plus backoff), which would otherwise hold the rejection back for ~30s.
                await LaunchFailedUnlessPrivateAsync(isPrivate, cmd.AgentId,
                    $"{(certificationCheck.Transient ? "reviewer_certification_transient" : "reviewer_certification_changed")}: {certificationCheck.Reason}.");

                // The self-heal: a certification mismatch usually means the advertisement is stale.
                // Nothing waits on it — the caller already has its answer. Republished even when the
                // local advertisement already reads the same, because the server's copy has just
                // proven to disagree with the installed binary.
                RefreshAdvertisedCapabilities("reviewer certification rejected", republishUnchanged: true);
                return new CommandOutcome(
                    CommandOutcomeKind.LaunchRejected,
                    agentId,
                    RejectReason: CommandRejectedReason.Semantic);
            }
        }

        WorktreeInfo?    worktree      = null;
        string?          mcpConfigPath = null;
        ResolvedAccount? account       = null;

        // Declared OUTSIDE the try so it is in scope in the catch blocks below: the failed-launch
        // cleanup must consult it to decide whether the worktree is ours to remove. A borrowed cwd
        // is the user's real checkout — never removed on any path.
        var snapshotBorrow = cmd.Borrowed && runtimeFactory.BorrowedReviewRequiresIndependentSnapshot;
        var work = resume?.Work
            ?? (cmd.SharedWorkspace is not null ? WorkLocation.Shared
              : cmd.Borrowed && !snapshotBorrow ? WorkLocation.BorrowedCwd
              : WorkLocation.OwnedWorktree);
        string? borrowedSnapshotSource = null;

        // The per-reviewer bridge token URL (if this is an unattended review-flow launch), hoisted to
        // method scope so the failure catch can revoke it when no AgentInstance was created to carry it.
        string? reviewerToken = null;

        // Hoisted like reviewerToken: a failed launch revokes it and deletes its files.
        ContextBridge?       contextBridge = null;
        ContextServerLaunch? contextServer = null;

        // Hoisted for the same reason: a launch that fails after the factory opened the journal must
        // be able to complete it, and remove a file no other incarnation has written to.
        TranscriptJournal? journal = null;

        // Hoisted so the finally below can drop a store batch no launch completed. Disposing after
        // Keep() is a no-op, so the success path and the post-publish cleanup path both stay correct.
        AttachmentStoreLease? storeLease = null;

        // Set the instant PublishAgent makes _agents[agentId] THIS launch's own instance. Without
        // it, the catch below can't tell "_agents already holds agentId" apart from "a different,
        // already-live incarnation holds it" — a pre-publish failure on the latter would route
        // through CleanupAgentAsync for the WRONG agent and leave this launch's own journal parked.
        var published = false;

        // Hoisted so the finally below can let go of what a launch no agent ever ran under took.
        LaunchRecording? recording = null;

        // Created here, ahead of the reviewer-token mint and the AgentInstance that will own it, so the
        // SAME instance reaches the permission-bridge grant, the ACP runtime and the AgentInstance —
        // one clock per launch, never three.
        var activityClock = resume?.Entry.Participant is { } participant
            ? CreateActivityClock(participant.ActivitySeq + 1, participant.AgeMs)
            : CreateActivityClock();

        CapacityReservation? capacity = null;

        try {
            capacity = TryReserveCapacity();
            if (capacity is null) {
                await LaunchFailedUnlessPrivateAsync(isPrivate, agentId, $"At max capacity ({_config.MaxConcurrentAgents} agents)");

                return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.DaemonCapacity);
            }

            // A local spawn was never held to the allowed-repo list, so neither is its resume. A scratch
            // launch names no repository to allow, find or report on. Every in-place route is authorized here the
            // way a borrowed directory is, which also admits a path below an allowed git root.
            // A relative path would resolve against the daemon's own working directory; it stays unresolved,
            // so the allow-list matches nothing and the launch is refused.
            var resolvedRepo = !cmd.ScratchWorkspace && !string.IsNullOrEmpty(repoPath) && Path.IsPathFullyQualified(repoPath)
                            && CanonicalPath.TryResolve(repoPath, out var resolved)
                ? resolved
                : null;

            if (!cmd.ScratchWorkspace && resume is not { Origin: "local" }
             && !await RepoAllowedAsync(resume is { Work: WorkLocation.InPlace } ? repoPath : resolvedRepo ?? repoPath, resume)) {
                await LaunchFailedUnlessPrivateAsync(isPrivate, agentId, $"Repo path not allowed: {repoPath}");

                return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
            }

            if (!cmd.ScratchWorkspace) {
                if (resolvedRepo is null || !Directory.Exists(resolvedRepo)) {
                    await LaunchFailedUnlessPrivateAsync(isPrivate, agentId, $"Repo path does not exist: {repoPath}");

                    return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
                }

                sourceRepo = resolvedRepo;
            }

            // Capture scope for an unattended launch into a named repo, ahead of every
            // review-specific check and of the worktree, so a refused launch never inspects a
            // repository it may not report on. A BORROWED launch is judged further down instead,
            // on the canonical path its authorization resolves.
            if ((isReview || isReviewFlow) && cmd is { Borrowed: false, ScratchWorkspace: false }
             && await RefuseOutOfCaptureScopeAsync(agentId, sourceRepo) is { } scopeRefusal) {
                return scopeRefusal;
            }

            if (isReview) {
                if (cmd.Review is not { } review) {
                    await LaunchFailedUnlessPrivateAsync(isPrivate, agentId, "Review launch missing PR info");

                    return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
                }

                // Final guard: re-validate that the chosen path's origin really
                // matches the PR's repo. The match the UI saw could have moved
                // (remote renamed, repo moved) between picker and launch.
                var actual = await GetOriginRemoteAsync(sourceRepo, _time);

                if (actual is null) {
                    await LaunchFailedUnlessPrivateAsync(isPrivate, agentId, $"No origin remote at {repoPath}");

                    return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
                }

                var expected = $"github.com/{review.Owner}/{review.Repo}";

                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)) {
                    await LaunchFailedUnlessPrivateAsync(isPrivate, agentId, $"Repo at {repoPath} no longer matches {review.Owner}/{review.Repo} (origin: {actual})");

                    return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
                }

                // The task goes in as the first message whatever the runtime: an agent given its
                // instructions any other way sits at an empty prompt until someone types. A prompt
                // the server sent narrows the review, so it follows the task rather than replacing it.
                var task = ReviewLaunchBuilder.TaskPrompt(review.Owner, review.Repo, review.PrNumber);
                prompt = string.IsNullOrEmpty(prompt) ? task : $"{task}\n\n{prompt}";
            }

            // "auto" means let the CLI decide — don't pass --effort at all
            if (string.Equals(effort, "auto", StringComparison.OrdinalIgnoreCase)) {
                effort = null;
            }

            // Validate effort level before expensive worktree setup
            if (!string.IsNullOrEmpty(effort) && !ValidEffortLevels.Contains(effort)) {
                await LaunchFailedUnlessPrivateAsync(isPrivate, agentId, $"Invalid effort level: {effort}");

                return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
            }

            // A reviewer runs on the daemon's default account, where its MCP inventory and hooks are read.
            var resolution = cmd.Kind != LaunchKind.Default && !string.IsNullOrEmpty(cmd.AccountId)
                ? new AccountResolutionOutcome(null, $"{AccountResolution.Unavailable}: a {(isReview ? "review" : "review-flow")} launch runs on the default account")
                : ResolveAccount(cmd.Vendor, cmd.AccountId, resume?.Entry.Launch);

            // A failure, not a rejection: the refusal reaches the caller by name, never as a generic rejection.
            if (resolution.Refusal is { } refusal) {
                if (resume is not null) resume.AccountRefusal = refusal;
                await LaunchFailedUnlessPrivateAsync(isPrivate, agentId, refusal);

                return new CommandOutcome(CommandOutcomeKind.LaunchFailedCleaned, agentId);
            }

            account = resolution.Account;

            LogLaunching(agentId, repoPath, cmd.Vendor, effort ?? "default", effectiveModel);

            // Review launches base the worktree on the PR head ref so the agent
            // works against the PR's actual state, not the local HEAD.
            var baseRef = isReview && cmd.Review is { } reviewInfo
                ? $"refs/pull/{reviewInfo.PrNumber}/head"
                : cmd.BaseRef;

            // A directory under the allowed tree can be swapped for a link after the check above. Re-walked
            // with no await before worktree creation, which pins the source as it resolves on entry.
            if (resume is null && cmd is { Borrowed: false, ScratchWorkspace: false } && !StillResolvesToItself(sourceRepo)) {
                await LaunchFailedUnlessPrivateAsync(isPrivate, agentId, $"Repo path changed after it was allowed: {repoPath}");

                return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
            }

            if (resume is { Joins: { } rejoined }) {
                var join = await SharedWorkspaces.JoinAsync(agentId, rejoined, resumedFrom: resume.Worktree.Path);
                if (join.Refusal is { } joinRefused) {
                    await LaunchFailedUnlessPrivateAsync(isPrivate, agentId, joinRefused);

                    return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
                }

                worktree = WorktreeInfo.Borrowed(join.Path!);
            } else if (resume is { Work: WorkLocation.Shared }) {
                var join = await SharedWorkspaces.RejoinAsync(agentId, resume.Worktree.Path);
                if (join.Refusal is { } joinRefused) {
                    await LaunchFailedUnlessPrivateAsync(isPrivate, agentId, joinRefused);

                    return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
                }

                worktree = WorktreeInfo.Borrowed(join.Path!);
            } else if (resume is not null) {
                worktree = resume.Worktree;
            } else if (cmd.SharedWorkspace is { } shared) {
                // The wire path only names the tree; the store's path is the one launched into.
                var join = await SharedWorkspaces.JoinAsync(agentId, shared);
                if (join.Refusal is { } joinRefused) {
                    await LaunchFailedUnlessPrivateAsync(isPrivate, agentId, joinRefused);

                    return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
                }

                worktree = WorktreeInfo.Borrowed(join.Path!);
            } else if (cmd.Handoff is not null) {
                using var handoffCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, cancel);
                var handoff = await PrepareHandoffAsync(cmd, sourceRepo, handoffCts.Token);
                if (handoff.Refusal is { } handoffRefused) {
                    await LaunchFailedUnlessPrivateAsync(isPrivate, agentId, handoffRefused);

                    return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
                }

                worktree = handoff.Worktree!;
                prompt   = handoff.Prompt;
            } else if (cmd.Borrowed) {
                // Defense-in-depth re-authorization: the server already probed this cwd, but the
                // daemon NEVER borrows a path just because the server said so (TOCTOU-safe). The
                // reason is surfaced verbatim to the server via the catch → LaunchFailedAsync below;
                // the server keys off the `borrow_auth_failed:` prefix.
                var auth = await new BorrowAuthorizer(_config).AuthorizeBorrowAsync(cmd.BorrowCwd ?? "");

                if (!auth.Allowed) {
                    throw new InvalidOperationException($"borrow_auth_failed: {auth.Reason}");
                }

                // The canonical cwd is the one that will actually be run — a borrow may sit below
                // its repository root, and judging the root would miss a list entry naming the
                // subdirectory itself. It is only known here, too: a symlink retargeted between the
                // request and this resolution would otherwise hand the runtime a checkout no list
                // was compared against. Before the snapshot, so a refusal copies nothing.
                // The repo key still resolves from here, since it walks up to the root.
                if ((isReview || isReviewFlow)
                 && await RefuseOutOfCaptureScopeAsync(agentId, auth.CanonicalCwd)
                        is { } borrowScopeRefusal) {
                    return borrowScopeRefusal;
                }

                if (snapshotBorrow) {
                    borrowedSnapshotSource = auth.CanonicalCwd
                        ?? throw new InvalidOperationException("borrow_auth_failed: canonical_cwd_missing");
                    var snapshotGitRoot = auth.CanonicalGitRoot
                        ?? throw new InvalidOperationException("borrow_auth_failed: not_a_git_repository");
                    worktree = await _worktreeManager.CreateBorrowedSnapshotAsync(
                        snapshotGitRoot, borrowedSnapshotSource, AgentWorkspaceNames.BorrowedSnapshot(agentId), _shutdownCts.Token);
                } else {
                    // Direct borrowed runtimes have their own certified read-only boundary.
                    worktree = WorktreeInfo.Borrowed(auth.CanonicalCwd!);
                }
            } else if (cmd.ScratchWorkspace) {
                worktree = await _worktreeManager.CreateScratchAsync(AgentWorkspaceNames.Scratch(agentId), _shutdownCts.Token);
            } else {
                worktree = await _worktreeManager.CreateAsync(sourceRepo, baseRef: baseRef);
            }

            if (cmd.ScratchWorkspace) repoPath = sourceRepo = worktree.Path;

            // The checkout the agent runs in is what the session's repo policy file means — the same
            // trust boundary the local seams read. Bound once here so the whole run is judged against
            // one set of documents. A policy that cannot be built is not a launch failure: the launch
            // proceeds with no snapshot, and the permission seam falls back to prompting.
            PolicySnapshot? policySnapshot = null;
            var policyUnavailable = false;
            try {
                policySnapshot = _policySnapshots?.BuildFor(worktree.Path);
            } catch (Exception ex) {
                LogPolicySnapshotBuildFailed(ex, agentId);
                policyUnavailable = true;
            }

            // The documents this run is judged against, enqueued BEFORE the runtime starts: the ACP
            // runtime queues its opening prompt inside StartAsync, so an immediate
            // session/request_permission would otherwise put a decision event ahead of the snapshot
            // it names, and the event lane preserves insertion order. Keyed by the agent id — no
            // vendor session id exists yet.
            if (!isPrivate && policySnapshot is { IsEmpty: false } uploadable) {
                if (uploadable.Degraded)
                    LogPolicySnapshotDegraded(agentId,
                        uploadable.Degradations.Count > 0 ? uploadable.Degradations[0] : "unspecified");
                _ = _server.AppendAgentRunEventAsync(agentId, PolicyWire.ToUpload(agentId, uploadable));
            }

            // Fails the launch rather than starting an agent whose prompt talks about files it has
            // not got. The refusal is keyed to the RESOLVED work location: a borrowed request that
            // materialised into an independent snapshot owns that snapshot and can be written to.
            // A shared tree is the whole group's, so nothing fetched for one guest goes into it.
            var placement = work == WorkLocation.Shared ? AttachmentPlacement.DaemonStore : runtimeFactory.AttachmentPlacementFor(cmd.Kind);
            string? attachmentsDirectory = null;

            // Made up front, so a guest can be told it may read there before anything is sent to it.
            if (work == WorkLocation.Shared) {
                storeLease           = _attachmentStore.Lease(agentId);
                attachmentsDirectory = _attachmentStore.DirectoryFor(agentId);
                Directory.CreateDirectory(attachmentsDirectory);
            }

            if (attachmentIds is { Length: > 0 }) {
                if (AttachmentIds.Validate(attachmentIds) is { } invalid)
                    throw new InvalidOperationException($"attachments_refused: {invalid}");

                if (placement == AttachmentPlacement.Worktree && work is WorkLocation.BorrowedCwd or WorkLocation.InPlace)
                    throw new InvalidOperationException(
                        $"attachments_refused: {AttachmentRefusals.NeedsOwnedWorktree}");

                var root = placement == AttachmentPlacement.DaemonStore
                    ? _attachmentStore.DirectoryFor(agentId)
                    : Path.Combine(worktree.Path, ".attached");

                // Taken BEFORE the fetch: every exit between here and registration disposes it, and
                // only a published agent keeps the directory.
                if (placement == AttachmentPlacement.DaemonStore) storeLease ??= _attachmentStore.Lease(agentId);

                // A local stop ends the fetch as it ends the handshake.
                using var fetchCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, cancel);
                var fetch = await _attachmentFetcher.FetchAsync(root, placement, attachmentIds, fetchCts.Token);

                if (fetch.Batch is null) {
                    LogAttachmentFetchFailed(agentId, fetch.FailedId, fetch.Error);

                    throw new InvalidOperationException(
                        $"attachment_unavailable: {fetch.FailedId}: {fetch.Error}");
                }

                var suffix = AttachmentTrailer.For(fetch.Batch.Paths);
                prompt = string.IsNullOrEmpty(prompt) ? suffix : $"{prompt}\n\n{suffix}";
            }

            // An unattended review-flow reviewer must auto-approve its kcap tool calls (no human is
            // present): mint a dedicated bridge token bound to the launch's read-only kcap allowlist
            // and hand the reviewer that token's URL as KCAP_DAEMON_URL. An invalid allowlist fails
            // the launch FAST rather than falling back to a prompt that would hang.
            var daemonBridgeUrl    = _permissionBridge.BaseUrl;
            var effectiveAllowlist = cmd.McpAllowlist;
            string? reviewContextCapabilityUrl = null;
            string? flowResultCapabilityUrl    = null;

            // Whether this reviewer's kcap-flow-result channel must deliver through a daemon-brokered
            // capability instead of authenticating for itself. The channel resolves its credential
            // from its own config root, which hangs off HOME — so the question is whether the launch
            // runs under the daemon user's HOME, and there are two independent causes of its not doing
            // so, one owned by the launch and one by the runtime:
            //
            //   • a borrowed snapshot, whose OS sandbox moves HOME into a per-launch state dir, and
            //   • a runtime that isolates HOME on every review it serves (Antigravity), which borrows
            //     nothing at all and is therefore unreachable through the first.
            //
            // The borrowed arm stays unconditional rather than being narrowed to the sandboxed vendors:
            // the snapshot lane has delivered through the broker since #488, and a snapshot runtime that
            // keeps its own HOME (Cursor) losing that is a behaviour change nothing here asks for.
            //
            // Computed ONCE and used for the mint, the forwarder and the context, so the grant that
            // serves the submit path and the env the channel is launched with cannot disagree.
            var brokeredResultDelivery = snapshotBorrow
                                      || (isReviewFlow && runtimeFactory.ReviewFlowRedirectsHome);

            // A token record is minted for the union of three independent authorities: Codex's
            // unattended permission allowlist, a borrowed snapshot's immutable review context, and a
            // brokered result channel's submit forwarder. Direct Codex keeps its permissions-only
            // grant; every other reviewer here gets an empty permission set plus whichever capability
            // it needs. One record means one revocation cannot drift.
            var codexReviewer = isReviewFlow &&
                string.Equals(cmd.Vendor, "codex", StringComparison.OrdinalIgnoreCase);
            if (codexReviewer || brokeredResultDelivery) {
                if (daemonBridgeUrl is null)
                    throw new InvalidOperationException(
                        "An unattended reviewer's capabilities require the local permission bridge.");

                string[] reviewerServers = [];
                if (codexReviewer &&
                    !KcapMcpRegistry.TryResolveReviewFlowAllowlist(
                        cmd.McpAllowlist, out reviewerServers, out var rejected)) {
                    await LaunchFailedUnlessPrivateAsync(isPrivate, agentId,
                        $"Review-flow reviewer MCP allowlist contains a server that is not auto-approvable: '{rejected}'.");

                    await LeaveFailedLaunchAsync(agentId, work, worktree, createdWorktree: true);

                    return new CommandOutcome(CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
                }

                var reviewGeneration = snapshotBorrow
                    ? worktree.ReviewContextGeneration
                      ?? throw new InvalidOperationException(
                          "borrowed_snapshot_review_context_missing")
                    : null;
                var reviewerUrl = _permissionBridge.RegisterReviewerToken(
                    reviewerServers, reviewGeneration, activityClock,
                    new AttributedAgent(agentId, policySnapshot,
                        codexReviewer ? CodexPosturePolicy.Reviewer(work, isReview, isReviewFlow, null) : null,
                        PolicyUnavailable: policyUnavailable, Unattended: true),
                    // Only a reviewer that cannot reach its own token store gets a submit forwarder.
                    // Every other reviewer authenticates for itself and must NOT be handed a
                    // daemon-credentialed relay it has no need for. Withholding it also keeps the
                    // endpoint 404 rather than merely unused.
                    submitForwarder: brokeredResultDelivery ? ForwardFlowSubmissionAsync : null);
                reviewerToken = reviewerUrl; // the URL doubles as the revoke handle
                if (codexReviewer) {
                    daemonBridgeUrl = reviewerUrl;
                    effectiveAllowlist = reviewerServers;
                }
                if (snapshotBorrow)
                    reviewContextCapabilityUrl = reviewerUrl +
                        "/review-context/workspace-mcp-configs";
                // The capability IS the reviewer grant, so revoking that one token closes the submit
                // path in the same operation that closes the read path a borrowed launch also holds.
                // A separately-minted token could outlive the first and leave a live submit path
                // after the reviewer is gone.
                if (brokeredResultDelivery) flowResultCapabilityUrl = reviewerUrl;
            }

            // Only an interactive launch carries the reserved server; a review launch's MCP surface is its own. The server
            // may ask for one this daemon no longer advertises, so the advertisement's own test is applied again.
            if (cmd.ContextTools is { Length: > 0 } contextTools && !isReview && !isReviewFlow && ContextServerReady()
             && runtimeFactory.ContextCapabilities(null).Contains(HostedVendorCapabilities.ReservedServer)) {
                contextBridge = MintContextBridge(agentId, activityClock);
                if (contextBridge is not null)
                    contextServer = ContextServerLaunch.For(_pidRecordRoot, contextBridge.File, contextTools);
            } else if (cmd.ContextTools is { Length: > 0 } && !isReview && !isReviewFlow) {
                LogContextToolsIgnored(agentId, cmd.Vendor);
            }

            journal = TranscriptJournal.ForAgent(_pidRecordRoot, agentId, _logger, _time);

            var pinnedSessionId = cmd.ResumeSessionId is null ? MintPinnedSessionId(cmd) : null;
            var kcapSessionId = cmd.KcapSessionId
                ?? (cmd.ResumeSessionId is null && cmd.ResumeInPlace is null && resume is null ? KcapSessionIds.Mint() : null);

            var runtimeCtx = new RuntimeStartContext(
                AgentId: agentId,
                Vendor: cmd.Vendor,
                SourceRepoPath: sourceRepo,
                Worktree: worktree,
                Prompt: prompt,
                // For an explicit-model reviewer launch, launch with the server-pinned
                // LaunchModel VERBATIM (the launcher passes ctx.Model straight to the argument list —
                // never recanonicalized). effectiveModel (computed once above) resolves this. The
                // registered AgentInstance below reads the same local for PTY runtimes; an ACP
                // runtime instead registers the handshake-confirmed model (see registeredModel),
                // which can only narrow this request, never substitute a different one.
                Model: effectiveModel,
                DroppedModelPick: droppedModelPick,
                Effort: effort,
                Tools: tools,
                IsReview: isReview,
                IsReviewFlow: isReviewFlow,
                Review: cmd.Review,
                Cols: HostedPtyCols,
                Rows: HostedPtyRows,
                ServerUrl: _config.ServerUrl,
                DaemonBridgeUrl: daemonBridgeUrl,
                CapacitorPath: _config.CapacitorPath,
                McpAllowlist: effectiveAllowlist,
                Work: work,
                DaemonId: _daemonId,       // child env markers for the OrphanReaper scan
                DaemonEpoch: _daemonEpoch,
                DaemonName: _config.Name,
                IsBorrowedSnapshot: snapshotBorrow,
                ReviewContextCapabilityUrl: reviewContextCapabilityUrl,
                FlowResultCapabilityUrl: flowResultCapabilityUrl,
                RequiresBrokeredResultDelivery: brokeredResultDelivery,
                CodexPosture: cmd.CodexPosture,
                // Handed to the factory so it can wire the clock onto the runtime BEFORE StartAsync —
                // assigning it after that call returns silently defeats every handshake stage stamp.
                ActivityClock: activityClock,
                // Carried verbatim; the ACP factory resolves it (non-review-flow launches only) into the
                // interaction bridge's preset.
                AcpPermissionPreset: cmd.AcpPermissionPreset,
                // Carried verbatim; the Codex app-server factory branches thread/start -> thread/resume
                // on it for a parked reviewer relaunch. Ignored by every other runtime.
                ResumeSessionId: cmd.ResumeSessionId,
                PermissionMode: cmd.PermissionMode,
                // The same instance the AgentInstance below carries, so a factory that judges an
                // action during its own startup uses the documents this launch was reported with.
                PolicySnapshot: policySnapshot,
                Journal: journal,
                FlowRole: isReviewFlow ? cmd.FlowRole : null,
                IsPrivate: isPrivate,
                PinnedSessionId: pinnedSessionId,
                RequestedTransport: resume?.Entry.Transport,
                ExpectedRuntimeTransport: cmd.ExpectedRuntimeTransport,
                PersistenceProbe: () => _agents.TryGetValue(agentId, out var bound) ? bound.AcpForwarder?.Forwarder : null,
                Account: account,
                LaunchDispatchId: cmd.LaunchDispatchId,
                AttachmentsDirectory: attachmentsDirectory,
                ContextServer: contextServer,
                Posture: PostureOf(cmd),
                RerunsCutTurn: resume?.RerunsCutTurn == true
            );

            HostedRuntimeStart start;

            // Captured BEFORE the spawn so the transcript-based session-id fallback
            // (DetectSessionIdAsync) can filter the shared project/rollout dir to files
            // written by THIS agent's process, not the user's earlier sessions.
            var spawnedAtUtc = _time.GetUtcNow().UtcDateTime;

            if (resume is null) WritePreStartLedger(cmd, prompt, effectiveModel, effort, worktree, work, consent, pinnedSessionId, kcapSessionId, account);

            // The process's first hook can run before anything after the start has, so the claim comes first.
            var knownSession = pinnedSessionId ?? cmd.ResumeSessionId ?? resume?.Entry.VendorSession;
            recording = await RecordLaunchAsync(agentId, cmd.Vendor, knownSession, isPrivate, worktree, account, skipTitle: knownSession != pinnedSessionId);
            if (recording is not null) runtimeCtx = runtimeCtx with { InputLog = recording.InputLog };

            // Make this launch describable for the duration of the handshake below: the AgentInstance
            // does not exist until StartAsync returns, so without this the out-of-cycle report each
            // SetLaunchStage fires would omit the very agent it is reporting a stage for.
            using var pendingLaunch = isPrivate ? null : TrackPendingLaunch(
                agentId, cmd.Kind, cmd.FlowRunId, cmd.FlowRole, activityClock,
                vendor: cmd.Vendor, repoPath: repoPath, title: startTitle?.Text ?? AgentStartTitle.Shorten(prompt), account: account,
                kcapSessionId: kcapSessionId);

            try {
                // A resume's start also ends with its attempt, so a stop during the handshake does not wait for the vendor.
                // A fresh launch's start ends with a local stop the same way.
                using var startCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, resume?.Token ?? cancel);
                start = await runtimeFactory.StartAsync(runtimeCtx, startCts.Token);
            } catch (Exception ex) when (ex is CodexHooksNotInstalledException or CodexReviewerMcpIsolationException
                                            or CodexUnsupportedWindowsException) {
                // CodexHooksNotInstalledException: hooks preflight failed in Prepare.
                // CodexReviewerMcpIsolationException: the review-flow reviewer's inherited MCP
                // servers could not be authoritatively enumerated, so the recursion guard cannot be
                // proven — fail the launch CLOSED rather than spawn a reviewer that might inherit a
                // flow-starting server.
                // CodexUnsupportedWindowsException: Windows build older than 10.0.17763, where
                // Codex's Windows sandbox does not exist — carries the version + doc link.
                // All map to the same cleanup path.
                // DescribeLaunchFailure covers a null/whitespace ex.Message with the typed
                // fallback; these three exception types always carry a real message, but every
                // LaunchFailed send site routes through the same fallback rather than assuming so.
                await LaunchFailedUnlessPrivateAsync(isPrivate, agentId, AcpHostedAgentRuntimeFactory.DescribeLaunchFailure(ex));

                // No AgentInstance was created, so CleanupAgentAsync won't run — revoke the reviewer
                // token here (if we minted one) so it doesn't leak into the live-token set.
                if (reviewerToken != null) _permissionBridge.RevokeReviewerToken(reviewerToken);
                RetireContextBridge(contextBridge, contextServer);

                // No AgentInstance was created here either, so the journal is otherwise never
                // completed or deleted — this arm returns before the outer catch below.
                await DiscardFailedLaunchJournalAsync(journal, agentId);
                if (resume is null) DiscardFailedLaunchLedger(agentId);

                // Only a tree this launch created goes; a borrowed cwd is the user's checkout and a shared one the group's.
                await LeaveFailedLaunchAsync(agentId, work, worktree, createdWorktree: resume is null);

                return new CommandOutcome(CommandOutcomeKind.LaunchFailedCleaned, agentId);
            }

            mcpConfigPath = start.McpConfigPath;
            var runtime = start.Runtime;

            // No clock assignment here, deliberately: the ACP factory already wired the SAME instance
            // onto the runtime before the handshake ran. Assigning it post-hoc at this point would
            // leave it null for the whole handshake and defeat every stage stamp.

            LogAgentSpawned(agentId, runtime.Pid, worktree.Path, runtimeFactory.Vendor);

            var cts = new CancellationTokenSource();

            // Applied-posture echo, stamped only for an interactive Codex launch on a daemon-owned
            // worktree. A review-flow or PR-review launch reports nothing (its posture is the
            // containment invariant, not a choice), and neither does a borrowed one. Both borrow
            // conditions are tested: `work` alone is not enough, because a snapshot-backed borrow
            // maps to OwnedWorktree while still being a borrow the caller never chose a posture for.
            (string Sandbox, string Approval)? appliedPosture =
                string.Equals(cmd.Vendor, "codex", StringComparison.OrdinalIgnoreCase)
             && cmd is { Kind: LaunchKind.Default, Borrowed: false }
             && work is WorkLocation.OwnedWorktree or WorkLocation.InPlace or WorkLocation.Shared
                    ? CodexPosturePolicy.Resolve(work, isReviewFlow, cmd.CodexPosture, PostureOf(cmd))
                    : null;

            // The permission bridge can never prompt under `never`, and danger-full-access reaches
            // outside the worktree entirely. The dashboard warns the user before launch; this is the
            // operator-side record of what actually ran.
            if (appliedPosture is { } applied
             && (string.Equals(applied.Approval, "never", StringComparison.Ordinal)
              || string.Equals(applied.Sandbox, "danger-full-access", StringComparison.Ordinal))) {
                LogBridgeDefeatingPosture(agentId, applied.Sandbox, applied.Approval);
            }

            // An ACP runtime confirms its running model during the StartAsync handshake:
            // Transcript.ResolvedModel is the applied selection, or — when no model was requested —
            // the handshake's current model. It is null when a REQUESTED model did not take (no
            // availableModels match / the agent rejected it) OR when a no-request launch published no
            // current marker; the vendor default runs with no known id in both. Register that
            // CONFIRMED value (null included) rather than a requested-but-unconfirmed one: agent.Model
            // feeds AgentRegisteredAsync (live model chip + hosted_agent_started analytics),
            // AgentRunStarted (agent_runs), every reconnect re-registration, and the local supervision
            // status payload (SnapshotAgentsForStatus). Only PTY runtimes (Transcript is null) fall
            // back to effectiveModel.
            var registeredModel = start.Transcript is { } confirmed ? confirmed.ResolvedModel : effectiveModel;

            // Stamped here rather than from spawnedAtUtc above: the handshake runs between the two,
            // and LastOutputAt anchors the stuck-in-Starting window while CreatedAt is the age the
            // server and the rail report.
            var startedAtUtc = _time.GetUtcNow().UtcDateTime;
            var resumedSessionId = resume?.Entry.SessionId;
            if (string.Equals(cmd.Vendor, "claude", StringComparison.OrdinalIgnoreCase) && cmd.ResumeSessionId is { } requestedSession
             && SessionIds.Canonical(resumedSessionId) != SessionIds.Canonical(requestedSession))
                resumedSessionId = null;

            var agent = new AgentInstance(agentId, prompt, registeredModel, effort, repoPath, cmd.Vendor, runtime, worktree, cts, account) {
                CreatedAt = startedAtUtc, LastOutputAt = startedAtUtc, KcapSessionId = kcapSessionId,
                // Set in the initializer, not after: PublishAgent below is the first snapshot anyone
                // reads, and RegisterAgentAsync after it can stall on a server outage.
                SessionId           = start.Transcript is { } t ? SessionIds.Canonical(t.AcpSessionId) : resumedSessionId,
                VendorSession       = start.Runtime.VendorResumeToken ?? start.Transcript?.AcpSessionId ?? pinnedSessionId ?? cmd.ResumeSessionId ?? resume?.Entry.VendorSession,
                TranscriptPath      = start.Transcript is null ? null : journal.IsOpen ? journal.Path : null,
                Journal             = start.Transcript is null ? null : journal,
                ActivityClock       = activityClock,
                McpConfigPath       = mcpConfigPath,
                CurrentCols         = HostedPtyCols,
                CurrentRows         = HostedPtyRows,
                Work                = work,
                ScratchWorkspace    = cmd.ScratchWorkspace,
                SandboxPolicy       = appliedPosture?.Sandbox,
                ApprovalPolicy      = appliedPosture?.Approval,
                // A review launch reports no posture but still runs on Codex auto-review, which the
                // permission bridge must know to leave its requests to Codex.
                ApprovalsReviewer   = string.Equals(cmd.Vendor, "codex", StringComparison.OrdinalIgnoreCase)
                    ? CodexPosturePolicy.Reviewer(work, isReview, isReviewFlow, appliedPosture is null ? null : cmd.CodexPosture)
                    : null,
                // Echoed on AgentRegistered for the dashboard chip; carried verbatim from the command
                // so a reconnect re-registration reports the same value. Only ever set for an
                // interactive ACP launch (the policy above rejects any other shape).
                PermissionPreset    = cmd.AcpPermissionPreset,
                PolicySnapshot      = policySnapshot,
                PolicyUnavailable   = policyUnavailable,
                BridgedSinceStart   = resume is null && cmd.ResumeSessionId is null,
                ReviewerBridgeToken = reviewerToken,
                ContextBridge       = contextBridge,
                ContextServer       = contextServer,
                Posture             = new AgentPostureState(PostureOf(cmd)),
                InGroup             = cmd.ContextTools is { Length: > 0 } || work == WorkLocation.Shared,
                BorrowedSnapshotSource = borrowedSnapshotSource,
                Placement           = placement,
                Kind                = cmd.Kind,       // flow identity + kind for LiveAgents/status report
                FlowRunId           = cmd.FlowRunId,
                FlowRole            = cmd.FlowRole,
                RequesterUserId     = cmd.RequesterUserId,
                RequesterDisplay    = cmd.RequesterDisplay,
                InactivityBoundSeconds = cmd.InactivityBoundSeconds,
                StartTitle          = startTitle,
                ResumedFrom         = resume?.Entry.Launch,
                IsPrivate           = isPrivate,
                ContinuesAgentId    = resume?.Entry.InheritedAgentIds is [.., var predecessor] ? predecessor : null,
                ResumedSessionId    = ResumedSessionOf(resume?.Entry, cmd.ResumeSessionId),
                HandoffSource       = cmd.Handoff?.Source ?? resume?.Entry.Launch.HandoffSource,
                // Keeps the worktree and the entry through any failure until the resume is judged.
                ResumePending       = resume is { KeepsNothing: false }
            };
            // Before the agent can be reached, so no composer command passes ungated.
            if (!agent.IsPrivate && IsClaude(cmd.Vendor) && AcceptsTypedInput(cmd.Kind)) ListClaudeCommands(agent, worktree.Path);

            if (resume is null) {
                capacity.Publish(agent);
            } else if (!TryPublishResumed(agent, resume, capacity)) {
                await AbandonWithdrawnResumeAsync(agent, journal);

                return new CommandOutcome(CommandOutcomeKind.LaunchFailedCleaned, agentId);
            }
            published = true;
            if (recording is { Claimed: true }) _recorder!.StartForAgent(recording.Source);
            onPublished?.Invoke(agent);
            _ = WatchLaunchPromptAsync(agent);
            storeLease?.Keep();
            if (resume is null) WriteLedger(agent, cmd, "server", consent);
            hold.Dispose();

            // Capture the start-identity + write the durable PID record
            // immediately after the process exists (before registration) so a daemon crash right after
            // this leaves a reapable record. FAIL-CLOSED: a write/identity failure throws → the catch
            // routes it through the single-flight cleanup (the agent is already in _agents).
            PersistPidRecordOrThrow(agent, runtime.Pid, runtime.StartIdentity);

            var registration = await RegisterAgentAsync(agent);

            // A resume the server refused must not run under an id it holds no entry for; the resume
            // lane takes it from here, and the pending resume keeps the worktree and ledger entry.
            if (resume is not null && await ResumeRefusalAsync(agent, registration) is { } resumeRefusal) {
                resume.RefusedRegistration = resumeRefusal;

                // Read before cleanup, since a disposed runtime no longer knows its process, and checked again after it,
                // since cleanup kills once more.
                if (!await TerminateConfirmedAsync(agent)) resume.Survivor = SurvivorOf(agent);

                await CleanupAgentAsync(agentId);

                if (resume.Survivor is { } survivor && !ProcessStillOurs(survivor.Pid, survivor.Identity)) resume.Survivor = null;

                return new CommandOutcome(CommandOutcomeKind.LaunchFailedCleaned, agentId);
            }

            await DiscardReplacedInterruptedAsync(agent, cmd.ResumeSessionId);

            // The server drops a list for an agent it has not registered, so the callback, which flushes any list
            // captured during the ACP or Codex handshake, is attached only now. PTY runtimes never raise it.
            if (!agent.IsServerSilent) runtime.OnCommandsAvailable = commands => ReportCommands(agentId, commands);

            // A runtime with no terminal output never yields the output chunk that flips a PTY agent to Running, so it flips
            // here, its handshake done; left Starting, the heartbeat would stop it as stuck. A stop that landed during the
            // registration stands: Running sent after it would report a dying agent live.
            bool stopping;
            lock (_ledgerLock) stopping = agent.StopRequested;

            if (!runtime.EmitsTerminalOutput && !stopping) {
                SetAgentStatus(agent, "Running");
                agent.HasReceivedOutput = true;
                if (!agent.IsServerSilent) TrySendAgentStatus(agent, "Running", null, out _);

                // LaunchStage is Starting-only; cleared at the exact instant this agent leaves it.
                agent.ActivityClock.ClearLaunchStage();
            }

            // Bind + start live transcript forwarding for any runtime that exposes an ACP
            // transcript source (Cursor today; null for every PTY runtime — no branch taken for
            // claude/codex). Fire-and-forget from here, exactly like ReadAgentOutputAsync below: the
            // bind call is IsReady-gated and can block across a reconnect outage (ConnectionRetry),
            // and HandleLaunchAgent must never stall on it — a stalled launch would queue every OTHER
            // inbound hub command behind it on this daemon's single SignalR connection.
            // StartAcpForwardingAsync itself still enforces the load-bearing ordering (bind strictly
            // after RegisterAgentAsync above, strictly before any AcpSessionEvents) by awaiting the
            // bind before constructing the forwarder.
            // A private or refused agent records nothing, so there is no acceptance to wait for.
            if ((isPrivate || agent.RegistrationRefused) && start.Transcript is { Reopened: true } unrecorded) unrecorded.ReleaseFirstTurn();

            // A refused agent keeps running with nothing sent, so a held first turn goes out without the claim.
            if (agent.RegistrationRefused && start.Runtime.RequiresSourceClaimBeforeFirstTurn) _ = BeginRefusedFirstTurnAsync(agent, start.Runtime);

            if (agent.IsServerSilent && start.Transcript is { } silentTranscript) SettleUnboundTranscript(agent, silentTranscript);

            if (!agent.IsServerSilent && start.Transcript is { } transcript) {
                // Create + store the per-agent CTS BEFORE firing the setup task, so it exists for
                // FinalizeAgentRunAsync to cancel even if the agent finalizes before the bind below
                // ever resolves (see AgentInstance.AcpCts).
                var acpCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
                agent.AcpCts = acpCts;
                // A runtime that HOLDS its first turn (envelope-sourced hosted Codex) is
                // driven through the deferred-first-turn source-claim sequence — durable claim BEFORE the
                // first turn, then forward without re-binding, then confirm. Every other transcript
                // runtime (Cursor) keeps the single-phase bind-then-forward path.
                // The server refuses a bind or a claim from a connection it does not hold as the daemon's,
                // and nothing binds the session again, so neither goes out before the server holds the agent.
                var deferFirstTurn = start.Runtime.RequiresSourceClaimBeforeFirstTurn;
                _ = OnceRegisteredAsync(agent,
                    registered: () => deferFirstTurn
                        ? StartEnvelopeSourcedSessionAsync(agent, start.Runtime, transcript, cmd.Vendor, acpCts)
                        : StartAcpForwardingAsync(agent, transcript, cmd.Vendor, acpCts),
                    refused: () => {
                        SettleUnboundTranscript(agent, transcript);

                        // Nothing will accept a refused agent's events, and it keeps running.
                        if (transcript.Reopened && !deferFirstTurn) transcript.ReleaseFirstTurn();

                        return deferFirstTurn ? BeginRefusedFirstTurnAsync(agent, start.Runtime) : Task.CompletedTask;
                    });
            }

            if (start.Transcript is null && start.Runtime is IAcpInteractionSource interactions) {
                if (agent.IsServerSilent) {
                    interactions.ServerBindSettled(bound: false);
                } else {
                    var acpCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
                    agent.AcpCts = acpCts;
                    _ = OnceRegisteredAsync(agent,
                        registered: () => BindInteractionSessionAsync(agent, interactions, cmd.Vendor, acpCts),
                        refused: () => {
                            interactions.ServerBindSettled(bound: false);
                            return Task.CompletedTask;
                        });
                }
            }

            // Reconnect PID-record seam: a resume candidate's pid is
            // durably recorded at its spawn — before any handshake — through the SAME record + agent
            // identity machinery as the original launch (PersistPidRecordOrThrow refreshes
            // agent.StartIdentity too, so teardown's identity check tracks the live incarnation).
            // The record write THROWS on failure by contract; the runtime treats that as the
            // attempt failing and disposes the candidate. Wired here, after registration, because
            // no reconnect can begin before the launch path completes.
            if (runtime is AcpHostedAgentRuntime { ReconnectSupport: { } reconnectSupport }) {
                reconnectSupport.PidCallbacks = new AcpPidRecordCallbacks(
                    Record: pid => PersistPidRecordOrThrow(agent, pid, null),
                    Clear:  () => DeletePidRecord(agent.Id));
            }

            // The same seam at the exec-per-turn cadence: agy runs each round as its own short-lived
            // child, so the one-shot record above names turn 1's pid and nothing after it. Recording
            // per turn (and clearing on a confirmed turn exit) is what keeps the fail-closed contract
            // true for round 2 onward — the env-marker fallback cannot cover them, since
            // ComputeStartupReapComplete gates that scan on Linux and this reviewer is POSIX-only,
            // meaning macOS in practice. Wired here, after registration, for the same reason the ACP
            // branch is.
            if (runtime is AntigravityHostedAgentRuntime antigravity) {
                antigravity.PidCallbacks = new AgyPidRecordCallbacks(
                    Record: pid => PersistPidRecordOrThrow(agent, pid, null),
                    Clear:  () => DeletePidRecord(agent.Id));
            }

            StartHandoffTakeover(agent);

            // Start reading output
            _ = ReadAgentOutputAsync(agent);

            // Fallback session-id discovery: the primary link (the spawned harness's
            // session-start hook POSTing agent_host_id to /hooks/session-start) silently
            // breaks when the hook can't authenticate (e.g. expired kcap token → 401) or
            // doesn't land in time (an unattended/borrowed reviewer), leaving the agent
            // without a session id for correlation/display. The daemon can discover the id
            // itself from the transcript/rollout the harness writes and report it over its
            // own authenticated connection. Vendor-dispatched — Claude reads its per-worktree
            // project transcript, Codex reads its ~/.codex/sessions rollout; vendors without a
            // daemon-side locator no-op (the hook stays their only source). Best-effort
            // background task, cancelled with the agent — the server converges incarnations on
            // daemon liveness, so a missing id never blocks a launch.
            // Only a runtime that writes its own transcript has anything to discover: an
            // envelope-sourced one already carries its session id and the journal it is written to.
            if (start.Transcript is null) _ = DetectSessionIdAsync(agent, cmd.Vendor, spawnedAtUtc);

            // Report the resolved model so the server can display / validate the real model the agent
            // is running. Best-effort: never let a report failure break the launch. Sent once, so it
            // waits for the server to hold the agent.
            if (!agent.IsServerSilent && cmd.ExplicitReviewerModel is { } explicitReviewerModel) {
                // An explicit-model reviewer reports the concrete model on its own channel, keyed by the
                // LaunchAttemptId, so the server's one-shot waiter can validate and re-price it.
                _ = OnceRegisteredAsync(agent, () => {
                    ReportExplicitReviewerModel(agentId, cmd.Vendor, explicitReviewerModel, runtimeFactory);

                    return Task.CompletedTask;
                });
            } else if (!agent.IsServerSilent && string.Equals(cmd.Vendor, "codex", StringComparison.OrdinalIgnoreCase)) {
                // updateLocal only on the PTY path: an app-server Codex (Transcript present) already
                // registered its confirmed handshake model, which must not be overwritten locally.
                ReportResolvedModel(agent, cmd.Vendor, model, updateLocal: start.Transcript is null);
            }

            // The launch executed — the agent is registered.
            // The sequenced lane turns this into a terminal CommandAck(Processed) with a LIVE CurrentState read
            // at ack time; a fire-and-forget read loop that already finalized+cleaned the agent (e.g. an
            // immediate-exit runtime) reads as launch_failed_cleaned instead. Legacy callers ignore the value.
            return _agents.TryGetValue(agentId, out var launched)
                ? new CommandOutcome(CommandOutcomeKind.LaunchExecuted, agentId, launched.SessionId)
                : new CommandOutcome(CommandOutcomeKind.LaunchFailedCleaned, agentId);
        } catch (Exception ex) {
            LogLaunchFailed(ex, agentId);

            // A post-insert failure (this launch's own agent already in _agents — e.g. a throwing
            // RegisterAgentAsync) routes teardown through the single-flight CleanupAgentAsync
            // so it can't strand a live child. `published`, not ContainsKey: a pre-publish failure can
            // find agentId already occupied by a DIFFERENT, live incarnation, and CleanupAgentAsync
            // would then tear down that unrelated agent while leaking this launch's own journal.
            if (published) {
                await CleanupAgentAsync(agentId);
                // Never forward a null/whitespace ex.Message raw.
                await LaunchFailedUnlessPrivateAsync(isPrivate, agentId, AcpHostedAgentRuntimeFactory.DescribeLaunchFailure(ex));
                return new CommandOutcome(CommandOutcomeKind.LaunchFailedCleaned, agentId);
            }

            // No AgentInstance owns the journal, so complete it here.
            await DiscardFailedLaunchJournalAsync(journal, agentId);
            if (resume is null) DiscardFailedLaunchLedger(agentId);

            // If a reviewer token was minted before the failure and no AgentInstance was created to
            // own it, revoke it here so it can't linger in the bridge's live-token set.
            if (reviewerToken != null) _permissionBridge.RevokeReviewerToken(reviewerToken);
            RetireContextBridge(contextBridge, contextServer);

            // Only tear down a worktree we OWN. A borrowed cwd is the user's real checkout — never
            // remove it, its branch, or its Claude project symlink on a failed launch (mirrors the
            // normal-stop guard in CleanupAgentAsync). A borrowed launch
            // creates no worktree and no mirror here; its attachments, if its runtime places them in
            // the daemon store, are released by the lease in the finally below. StartAsync throwing
            // means mcpConfigPath was never assigned.
            if (worktree != null && resume is null && MayRemoveWorktree(work, worktree.Path, agentId)) {
                if (_launchers.TryGetValue(cmd.Vendor, out var launcherForCleanup)) {
                    try {
                        // Build a transient AgentInstance with a no-op PTY just so launcher.Cleanup
                        // can run its symlink/mcp-config teardown without a live agent.
                        var transient = new AgentInstance(
                            agentId,
                            prompt,
                            model,
                            effort,
                            repoPath,
                            cmd.Vendor,
                            new PtyHostedAgentRuntime(cmd.Vendor, NoopPtyProcess.Instance, _time),
                            worktree,
                            new CancellationTokenSource(),
                            account
                        ) {
                            CreatedAt     = _time.GetUtcNow().UtcDateTime,
                            LastOutputAt  = _time.GetUtcNow().UtcDateTime,
                            ActivityClock = CreateActivityClock(),
                            McpConfigPath = mcpConfigPath
                        };
                        launcherForCleanup.Cleanup(transient);
                    } catch (Exception cleanupEx) {
                        LogCleanupStepFailed(cleanupEx, "launcher.Cleanup (failed-launch)", agentId);
                    }
                }
            }

            await LeaveFailedLaunchAsync(agentId, work, worktree, createdWorktree: resume is null);

            // A factory failure before any AgentInstance exists lands here, so the fallback description is
            // the only cover a blank message gets. A resume whose attempt was cancelled ended by a stop or
            // a shutdown, not by failing.
            if (resume is null || ex is not OperationCanceledException)
                await LaunchFailedUnlessPrivateAsync(isPrivate, agentId,
                    cancel.IsCancellationRequested ? LaunchCancelledReason : AcpHostedAgentRuntimeFactory.DescribeLaunchFailure(ex),
                    LaunchFailureDetails.From(ex));

            // A pre-insert failure: the worktree, if any, was torn down and no agent was registered;
            // terminal for the sequenced lane.
            return new CommandOutcome(CommandOutcomeKind.LaunchFailedCleaned, agentId);
        } finally {
            capacity?.Dispose();

            if (recording is not null && !published) _recorder!.ReleaseLaunch(recording);

            if (storeLease is not null) {
                // Never drop a directory a LIVE incarnation under this id owns: a relaunch that fails
                // before publishing finds the previous agent still holding the id, and that agent's
                // batch is not this launch's to remove. Same rule the failed-launch journal keeps.
                if (_agents.ContainsKey(agentId)) {
                    if (!published) LogAttachmentsLeftToLiveAgent(agentId);
                    storeLease.Keep();
                }

                // The failure this launch already reported must stand: a cleanup fault here would
                // replace the outcome after LaunchFailedAsync has been sent.
                try { storeLease.Dispose(); }
                catch (Exception ex) { LogCleanupStepFailed(ex, "removing attachments (failed-launch)", agentId); }
            }
        }
    }

    /// <summary>Whether this daemon answers a hook's hand-over.</summary>
    internal bool RecordingIsOn => _recorder?.IsOn == true;

    /// <summary>Records a Claude session whose id is known ahead of its process. One the capture scope puts in scope is
    /// claimed. One it leaves to the hook gets an input log and nothing else, and is recorded once the hook hands it over.
    /// Null when this daemon won't record it, and the launch goes on as it always has: its hook hands over the session
    /// once there is an id, or starts a watcher.</summary>
    async Task<LaunchRecording?> RecordLaunchAsync(
            string agentId, string vendor, string? session, bool isPrivate, WorktreeInfo worktree, ResolvedAccount? account, bool skipTitle) {
        if (isPrivate || _recorder is not { Enabled: true } recorder || !IsClaude(vendor) || SessionIds.Canonical(session) is not { } canonical) return null;

        var verdict = await (await RecordingScopeAsync()).Verdict(worktree.Path);
        if (verdict == CaptureVerdict.OutOfScope) return null;

        var transcript = Path.Combine(ClaudePathsFor(account).ProjectDir(worktree.Path), $"{(Guid.TryParse(canonical, out var id) ? id.ToString("D") : canonical)}.jsonl");
        var source     = new RecordedSource(agentId, canonical, null, transcript, "claude", worktree.Path, skipTitle);

        if (verdict == CaptureVerdict.InScope && await recorder.ClaimAsync(source, _shutdownCts.Token))
            return new LaunchRecording(source, Claimed: true, recorder.InputLogForNewProcess(source));

        return await recorder.InputLogForUnclaimedLaunchAsync(source, _shutdownCts.Token) is { } log ? new LaunchRecording(source, Claimed: false, log) : null;
    }

    /// <summary>What the capture scope leaves this daemon to do. A claim would keep a session the hook's gate refuses from
    /// staying off the server, so only a session the scope settles in scope is taken ahead of its hook. Two profiles
    /// count: the daemon's own, which a service unit pins, and the active one, which is what a hosted hook reads, because
    /// <c>KCAP_URL</c> in its environment selects no profile.</summary>
    async Task<RecordingScope> RecordingScopeAsync() {
        var (outcome, snapshot) = await AppConfig.TryLoadProfileConfig(_config.ConfigRoot);

        if (outcome == ProfileConfigLoad.Unreadable) return RecordingScope.Unknown;

        var own    = snapshot.Profiles.GetValueOrDefault(_config.Profiles.Name) ?? _config.Profiles.Effective;
        var active = snapshot.Active;

        if (!AgentCaptureScope.Configured(own) && !AgentCaptureScope.Configured(active)) return RecordingScope.Open;

        var run = RepositoryDetection.DefaultRunner(_time);

        return new RecordingScope(
            Verdict: cwd => HookCaptureGate.VerdictAsync(cwd, own, active, _config.Home, _config.ConfigRoot, run, _time),
            MayImport: cwd => !AgentCaptureScope.IsOutOfScope(cwd, own, _config.Home, _config.ConfigRoot, _config.ServerUrl)
                           && !AgentCaptureScope.IsOutOfScope(cwd, active, _config.Home, _config.ConfigRoot, _config.ServerUrl));
    }

    /// <summary>Hands a recorder the transcript discovery found, for a source computed ahead of the launch.</summary>
    void FollowDiscoveredTranscript(AgentInstance agent, string sessionId, string path) {
        if (_recorder is { } recorder && IsClaude(agent.Vendor) && SessionIds.Canonical(sessionId) is { } canonical)
            _ = recorder.ObserveTranscriptAsync(new RecordedSource(agent.Id, canonical, null, path, "claude", agent.Worktree.Path, false));
    }

    static bool IsClaude(string vendor) => string.Equals(vendor, "claude", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Completes and, only when safe, deletes a journal from a launch that never produced an
    /// <see cref="AgentInstance"/> to own it — every pre-insert failure arm of
    /// <see cref="HandleLaunchAgentCore"/> routes here so none can drift from another. Only a
    /// file THIS launch created is removed, and only once the writer is proven gone: a rebind's
    /// failed launch must leave the prior incarnation's records where the app is already reading
    /// them.
    /// </summary>
    async Task DiscardFailedLaunchJournalAsync(TranscriptJournal? journal, string agentId) {
        if (journal is not { IsOpen: true }) return;
        var drained = await journal.CompleteAsync();
        if (!journal.CreatedFile || !drained) return;

        using var lease = await JournalPathLocks.Shared.AcquireAsync(journal.Path, TranscriptJournal.LockBound, CancellationToken.None);
        if (lease is null) return;
        try { File.Delete(journal.Path); } catch (Exception deleteEx) { LogCleanupStepFailed(deleteEx, "deleting transcript journal (failed-launch)", agentId); }
    }

    /// <summary>
    /// Best-effort: report the model the agent will actually run to the server so the UI can
    /// show the real model instead of the dispatched value. Codex-only — the hub contract
    /// (ReportAgentResolvedModel) and the config resolution are Codex-specific, so the caller
    /// gates this on <c>vendor == "codex"</c>. The dispatched <paramref name="model"/> may be
    /// the "default" no-override sentinel (or empty), in which case Codex resolves the model from
    /// the launch's <c>config.toml</c> — we resolve the same value here. Never throws: a resolve/report
    /// failure must not break launch.
    /// </summary>
    void ReportResolvedModel(AgentInstance launched, string vendor, string model, bool updateLocal) {
        var agentId = launched.Id;

        try {
            var isDefault = string.IsNullOrEmpty(model) || string.Equals(model, "default", StringComparison.OrdinalIgnoreCase);

            var resolved = isDefault && string.Equals(vendor, "codex", StringComparison.OrdinalIgnoreCase)
                ? CodexResolvedModel(model, launched.Account)
                : model;

            if (string.IsNullOrEmpty(resolved)) return;

            // Surface it on the LOCAL status frame only for a runtime with no authoritative handshake
            // model — the PTY path (updateLocal). An app-server Codex already registered the confirmed
            // model at launch, so overwriting it with a config-derived value would show the wrong one;
            // and the unresolved "default" sentinel is never a real model to display.
            if (updateLocal
             && !string.Equals(resolved, "default", StringComparison.OrdinalIgnoreCase)
             && _agents.TryGetValue(agentId, out var agent))
                SetResolvedModel(agent, resolved);

            // Read at launch, since the config can change before the server holds the agent.
            _ = OnceRegisteredAsync(launched, () => _server.ReportAgentResolvedModelAsync(agentId, resolved));
        } catch (Exception ex) {
            LogReportResolvedModelFailed(ex, agentId);
        }
    }

    /// <summary>
    /// Best-effort: surface a hosted agent's reported slash commands locally and to the server for the
    /// composer's `/` picker. Invoked from the runtime's OnCommandsAvailable callback — an ACP update
    /// (on the connection read loop) or a flushed handshake snapshot (on the launch path). A later
    /// report replaces the list. Never throws: a report failure must not disturb the running agent.
    /// </summary>
    void ReportCommands(string agentId, IReadOnlyList<HostedAgentCommand> commands) {
        try {
            if (_agents.TryGetValue(agentId, out var agent)) {
                SetCommands(agent, commands);
                if (agent.IsServerSilent) return;
            }

            _ = _server.ReportAgentCommandsAsync(agentId, commands);
        } catch (Exception ex) {
            LogReportCommandsFailed(ex, agentId);
        }
    }

    /// <summary>Gates a Claude agent's composer commands on the list Claude gives, which also fills the composer's
    /// <c>/</c> picker. The server drops a list for an agent it does not hold yet, so the report waits for it to.</summary>
    void ListClaudeCommands(AgentInstance agent, string worktreePath) {
        var commands = new ClaudeComposerCommands(ListAsync, _time);
        agent.TerminalOnlyCommands = commands;
        _ = commands.Refresh(_shutdownCts.Token);

        async Task<IReadOnlyList<ClaudeCommand>> ListAsync(CancellationToken ct) {
            var listed = await ClaudeCommandProbe.ListAsync(
                _harnesses, worktreePath, agent.Account, _config.Home, _time, TimeSpan.FromSeconds(30), LogClaudeCommandProbe, ct);

            if (listed.Count > 0) {
                SetCommands(agent, [.. listed.Select(c => c.Listed)]);
                _ = OnceRegisteredAsync(agent, () => agent.Commands is { Count: > 0 } latest ? _server.ReportAgentCommandsAsync(agent.Id, latest) : Task.CompletedTask);
            }

            return listed;
        }
    }

    /// <summary>
    /// Reports the CONCRETE resolved model for an explicit-model reviewer launch via the
    /// dedicated <c>ReportExplicitReviewerModelResolved</c> channel. The concrete model is the exact,
    /// server-pinned <c>LaunchModel</c> the daemon launched with (never a recanonicalized or date-suffixed
    /// value — for Codex the slug-level equivalence key is date-SENSITIVE, so a date-suffixed
    /// session-metadata model would drift it; for Claude the family-level key absorbs any date, so the
    /// launch model's key still matches the pinned family anchor). The reported equivalence key is DERIVED
    /// from that concrete model via the vendor's own resolver so the server's key-equality validation is
    /// meaningful. Best-effort: a resolver-absent / unresolvable model or a send failure never breaks the
    /// launch — the server's report waiter then times out and fails the attempt CLOSED.
    /// </summary>
    void ReportExplicitReviewerModel(
            string agentId, string vendor, ExplicitReviewerModelLaunch block, IHostedAgentRuntimeFactory runtimeFactory) {
        try {
            var report = BuildExplicitReviewerModelReport(agentId, vendor, block, runtimeFactory.ReviewerModelResolver);

            if (report is null) {
                LogExplicitReviewerModelUnreportable(agentId, vendor, block.LaunchModel);
                return;
            }

            _ = _server.ReportExplicitReviewerModelResolvedAsync(report);
        } catch (Exception ex) {
            LogReportResolvedModelFailed(ex, agentId);
        }
    }

    /// <summary>
    /// Reads the top-level <c>model = "…"</c> from the launch layout's <c>config.toml</c>; falls back
    /// to <paramref name="fallback"/> when the file is missing/unreadable or has no top-level model key.
    /// </summary>
    string CodexResolvedModel(string fallback, ResolvedAccount? account) {
        var fromConfig = CodexConfigToml.ReadTopLevelModel(CodexPathsFor(account).ConfigToml);

        return string.IsNullOrWhiteSpace(fromConfig) ? fallback : fromConfig;
    }

    ClaudePaths ClaudePathsFor(ResolvedAccount? account) =>
        account is null ? _harnesses.Of<ClaudeHarness>().Paths : AccountLayouts.Claude(_config.Home, account.Directory);

    CodexPaths CodexPathsFor(ResolvedAccount? account) =>
        account is null ? _harnesses.Of<CodexHarness>().Paths : AccountLayouts.Codex(_config.Home, account.Directory);

    static readonly TimeSpan GitGuardTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Reads <c>git remote get-url origin</c> at <paramref name="repoPath"/>
    /// and normalises it to <c>host/owner/repo</c> form (or null if missing
    /// or if git times out / blocks on a credential prompt). Used as a final
    /// guard before a hosted PR review is launched, so it must never hang the
    /// launch path.
    /// </summary>
    static async Task<string?> GetOriginRemoteAsync(string repoPath, TimeProvider time) {
        try {
            var psi = new ProcessStartInfo("git", ["remote", "get-url", "origin"]) {
                WorkingDirectory       = repoPath,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                CreateNoWindow         = true,
                Environment = {
                    ["GIT_TERMINAL_PROMPT"] = "0",
                    ["GCM_INTERACTIVE"]     = "Never"
                }
            };

            using var proc = Process.Start(psi);

            if (proc is null) return null;

            using var cts = new CancellationTokenSource(GitGuardTimeout, time);

            try {
                await proc.WaitForExitAsync(cts.Token);
            } catch (OperationCanceledException) {
                try { ProcessTree.Kill(proc); } catch {
                    /* best-effort */
                }

                return null;
            }

            if (proc.ExitCode != 0) return null;

            var raw = (await proc.StandardOutput.ReadToEndAsync()).Trim();

            return string.IsNullOrWhiteSpace(raw) ? null : RemoteMatcher.NormalizeRemoteUrl(raw);
        } catch {
            return null;
        }
    }

    async Task ReadAgentOutputAsync(AgentInstance agent) {
        var cloud = TryStartCloudSink(agent);
        agent.CloudSink = cloud;
        var outputActivity = new TerminalOutputActivity();

        // An UNATTENDED reviewer (no human present) can wedge forever on a
        // one-time consent/trust dialog. Watch its PTY stream for the
        // known banners and fail the launch fast with an actionable reason instead of dying at the
        // server's session-id timeout. Only for unattended review-flow agents: an interactive agent's
        // human viewer can dismiss the prompt themselves, so we must not fail-fast for them.
        var answersTrust = agent.Vendor == "claude" && AnswersTrust(agent);
        var dialogDetector = agent is { Kind: LaunchKind.ReviewFlow, Runtime.EmitsTerminalOutput: true }
            ? new ConsentDialogDetector(watchesTrust: !answersTrust)
            : null;
        var screen = agent is { Vendor: "claude", Runtime.EmitsTerminalOutput: true }
            ? new ClaudeScreenWatcher(agent.CurrentCols, agent.CurrentRows)
            : null;
        var trustAnswerer = screen is not null && answersTrust ? new ClaudeTrustDialogAnswerer() : null;

        try {
            await foreach (var data in agent.Runtime.ReadOutputAsync(agent.ReadCts.Token)) {
                agent.LastOutputAt      = _time.GetUtcNow().UtcDateTime;
                agent.HasReceivedOutput = true;
                // Mode changes and cursor housekeeping prove liveness without starting a turn.
                agent.ActivityClock.AdvanceTerminalOutput(outputActivity.Observe(data));

                if (agent.Status == "Starting") {
                    SetAgentStatus(agent, "Running");
                    if (!agent.IsServerSilent) TrySendAgentStatus(agent, "Running", null, out _);
                    RescheduleQuietTurn();
                }

                if (screen is not null) NoteScreen(agent, screen, data);

                // The trust dialog renders before any session exists; once one does, nothing here is answered.
                if (trustAnswerer is not null) {
                    if (agent.SessionId is not null) trustAnswerer = null;
                    else if (trustAnswerer.Next(screen!.Text) is { } key) AnswerTrustDialog(agent, key);
                }

                // Consent/trust dialogs render once at startup, before any session exists. Once the
                // session is live, stop scanning so output that merely quotes a banner phrase (a
                // reviewer reading the detector's own source) can't latch a false wedge.
                if (dialogDetector is not null) {
                    if (agent.SessionId is not null) {
                        dialogDetector = null; // session live — release the detector + its window
                    } else if (dialogDetector.Observe(data) is { } wedgeReason) {
                        await FailWedgedLaunchAsync(agent, data, wedgeReason);
                        return; // stop reading — the finally runs finalize + cleanup (kills the wedged PTY)
                    }
                }

                // Ring append and every sink's enqueue happen under one lock, paired with attach
                // and with the cloud sink's resync taking their snapshots under it: a chunk lands
                // in exactly one of a snapshot and the live stream. Every TryEnqueue is
                // non-blocking — the read loop never awaits a consumer.
                lock (agent.SinksLock) {
                    agent.OutputBuffer.Append(data);
                    foreach (var sink in agent.LocalSinks) sink.TryEnqueue(data);
                    cloud?.TryEnqueue(data);
                }
            }
        } catch (OperationCanceledException) {
            /* expected on stop */
        } catch (Exception ex) {
            LogOutputReadError(ex, agent.Id);
        } finally {
            if (cloud is not null) {
                // Before finalization: the server deletes the mirror when the agent unregisters,
                // so nothing may be sent after that.
                try {
                    await cloud.StopAsync(_shutdownCts.IsCancellationRequested ? TimeSpan.Zero : CloudSinkOptions.DrainBound);
                } catch (Exception ex) {
                    LogCloudSinkStopFailed(ex, agent.Id);
                }

                lock (_cloudSinksLock) _cloudSinks.Remove(cloud);
                agent.CloudSink = null;
            }

            // On daemon shutdown the hub is going away and DisposeAsync owns local cleanup; the
            // server ends the sessions itself when the daemon disconnects.
            if (!_shutdownCts.IsCancellationRequested) {
                await FinalizeAgentRunAsync(agent);
            }
        }
    }

    /// <summary>A tree this daemon created, or a shared one it trusted for the group: Prepare wrote its trust, which a
    /// Claude started moments earlier can drop when it rewrites its config. The user's own checkout is theirs to trust.</summary>
    static bool AnswersTrust(AgentInstance agent) =>
        agent.Work == WorkLocation.Shared || agent is { Work: WorkLocation.OwnedWorktree, BorrowedSnapshotSource: null };

    void AnswerTrustDialog(AgentInstance agent, string key) {
        LogTrustDialogAnswered(agent.Id, key, agent.Worktree.Path);
        _ = SendAsync();

        async Task SendAsync() {
            try {
                await agent.Runtime.SendSpecialKeyAsync(key);
            } catch (Exception ex) {
                LogCleanupStepFailed(ex, "answering Claude's workspace-trust dialog", agent.Id);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Answered Claude's workspace-trust dialog ({Key}) for agent {AgentId} in the tree this daemon trusted: {Path}")]
    partial void LogTrustDialogAnswered(string agentId, string key, string path);

    /// <summary>Publishes a change in the menus on the live screen. The scrape runs on the PTY read
    /// and must not wait, and only a real change pulses status.</summary>
    void NoteScreen(AgentInstance agent, ClaudeScreenWatcher screen, byte[] data) {
        screen.Resize(agent.CurrentCols, agent.CurrentRows);
        var (usageLimit, dialog, promptShown) = screen.Observe(data);
        agent.Runtime.NoteTerminalDialog(dialog is not null);
        agent.Runtime.NotePromptShown(promptShown);
        if (Equals(agent.UsageLimit, usageLimit) && Equals(agent.TerminalDialog, dialog)) return;
        var limitReached = agent.UsageLimit is null && usageLimit is not null;
        var dialogChanged = !Equals(agent.TerminalDialog, dialog);
        agent.UsageLimit     = usageLimit;
        agent.TerminalDialog = dialog;
        // The menu names no window: the signal constrains every exhausted window, or stands as unknown when none is.
        if (limitReached)
            _readings?.Post(agent.Account, new ReadingObservation(
                _time.GetUtcNow(), Fresh: false, [], null, null, [new LimitSignal(null, null)],
                LimitReachedReported: false, LimitStateKnown: false));
        _statusNotifier.Pulse();
        if (dialogChanged && !agent.IsServerSilent) _ = ReportTerminalDialogAsync(agent, dialog);
    }

    /// <summary>Sends one agent's dialog reports one at a time, in call order: the server keeps whichever lands
    /// last, so a close overtaking the open before it would leave a closed dialog showing remotely.</summary>
    Task ReportTerminalDialogAsync(AgentInstance agent, TerminalDialogDto? dialog) {
        lock (agent.TerminalDialogReportGate) return agent.TerminalDialogReport = SendAfterAsync(agent.TerminalDialogReport);

        async Task SendAfterAsync(Task previous) {
            await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await _server.ReportAgentTerminalDialogAsync(agent.Id, dialog);
        }
    }

    /// <summary>
    /// Fails a launch that the PTY dialog detector caught wedged on a consent/trust dialog: reports
    /// an actionable <c>LaunchFailed</c> (so the server surfaces it instead of timing out silently),
    /// persists the terminal tail for post-mortem, terminates the wedged (still-alive) process, and
    /// cancels the read loop so its finally runs the normal finalize + cleanup. Sets Status="Failed"
    /// FIRST so FinalizeAgentRunAsync skips its own startup-failure classification (no double report).
    /// </summary>
    async Task FailWedgedLaunchAsync(AgentInstance agent, byte[] triggeringChunk, string reason) {
        LogConsentDialogWedge(agent.Id, reason);

        // The detector inspects a chunk BEFORE the read loop appends it to OutputBuffer, so append the
        // triggering chunk now — otherwise a banner delivered in the first chunk (the common case) is
        // absent from the persisted tail, defeating the very capture this log exists to preserve.
        // TerminalOutputBuffer.Append is self-synchronized; the read loop has stopped feeding it.
        agent.OutputBuffer.Append(triggeringChunk);

        // Capture the banner before termination/cleanup discards the buffer.
        PersistFailedLaunchLog(agent, reason);

        SetAgentStatus(agent, "Failed");
        agent.PendingEndReason = "consent_dialog_wedge";

        if (!agent.IsServerSilent) {
            _ = _server.LaunchFailedAsync(agent.Id, reason);
            TrySendAgentStatus(agent, "Failed", null, out _);
            _ = _server.AppendAgentRunEventAsync(agent.Id, new AgentRunStopped("failed", null, _config.InstanceId));
        }

        // The wedged process is still ALIVE on the dialog (unlike an ordinary startup failure, which
        // has already exited) — actively terminate it so it can't hold a daemon slot.
        try { await agent.Runtime.TerminateAsync(TimeSpan.FromSeconds(5)); } catch (Exception ex) { LogStopError(ex, agent.Id); }

        // Cancel the read loop's token so the fallback session-id poll (DetectSessionIdAsync)
        // stops too; the loop itself exits via the `return` at the call site.
        try { await agent.ReadCts.CancelAsync(); } catch { /* best-effort */ }
    }

    /// <summary>Best-effort: persist the tail of an agent's PTY output to the retained failed-launch
    /// log. Never throws (FailedLaunchLog swallows I/O errors) — a diagnostic write must not disturb
    /// teardown.</summary>
    void PersistFailedLaunchLog(AgentInstance agent, string reason) {
        var path = _failedLaunchLog?.Persist(agent.Id, agent.OutputBuffer.Snapshot(), reason);
        if (path is not null) LogFailedLaunchCaptured(agent.Id, path);
    }

    /// <summary>
    /// True when a published launch-window reap verdict (or its already-claimed report flag) forbids
    /// any NON-failure <c>AgentStatusChanged</c> for this agent — such a transition clears the
    /// <c>FailureReason</c> the verdict's <c>LaunchFailed</c> set server-side. The
    /// single source of that rule, consulted by every non-failure status emitter that can race the
    /// finalizer's report: the finalizer's own exit-code classification, the stop gate, and reconnect
    /// re-registration.
    ///
    /// <para>Both signals are read with proper cross-thread ordering — the flag via
    /// <see cref="System.Threading.Volatile"/>, the verdict via the runtime's
    /// lock-synchronised <see cref="ITerminationVerdictSource.ReadVerdict"/> — and ORed because the
    /// verdict is PUBLISHED (at reap-claim time) strictly before the finalizer's CAS flips the flag,
    /// so a same-tick emitter could otherwise read the flag as still 0 while the verdict already
    /// exists. Post-window reaps leave both false, preserving byte-identical teardown for that
    /// case.</para>
    /// </summary>
    static bool VerdictForbidsNonFailureStatus(AgentInstance agent) =>
        Volatile.Read(ref agent.LaunchFailureVerdictReported) != 0
     || (agent.Runtime is ITerminationVerdictSource runtime
         && runtime.ReadVerdict() is { ReapedInsideLaunchWindow: true });

    async Task FinalizeAgentRunAsync(AgentInstance agent) {
        try {
            // The registered-agent report seam, and the FIRST action here —
            // strictly before the process-exit wait below. The runtime's Verdict is published at
            // reap-CLAIM time (TryStartReap), not at process exit, so waiting on exit first would
            // only widen the race against the server's reviewer-readiness wait for no benefit.
            // Post-window reaps (ReapedInsideLaunchWindow == false) are deliberately NOT reported
            // here — that case keeps the ordinary teardown (a documented residual).
            // ReadVerdict (not the plain Verdict property): the reap that produced this verdict can be
            // racing us on another thread, publishing it at the tail of a critical section its own
            // _cts.Cancel() drove us into — reading the plain property there sees null and skips the
            // report permanently. ReadVerdict blocks until the claim has committed.
            if (agent.Runtime is ITerminationVerdictSource runtime
                && runtime.ReadVerdict() is { ReapedInsideLaunchWindow: true } verdict
                && Interlocked.CompareExchange(ref agent.LaunchFailureVerdictReported, 1, 0) == 0) {
                // Force terminal Failed BEFORE the report await, not after. A concurrent
                // status emitter — a reconnect re-registration, a racing stop — must observe the
                // failure state so it cannot emit a non-failure AgentStatusChanged that clears the
                // FailureReason the LaunchFailed below is about to set server-side. Setting it here
                // also makes the exit-code-driven classification further down a no-op for this agent.
                // The CAS above (already committed) and this status are both visible before we await.
                SetAgentStatus(agent, "Failed");

                if (!agent.IsServerSilent) {
                    // Own try/catch, deliberately separate from this method's own outer one below —
                    // a report fault must never skip CleanupAgentAsync or the normal unregister
                    // (capacity decrement + the durable death record ride AgentUnregistered and must
                    // still run exactly once).
                    try {
                        await _server.LaunchFailedAsync(
                            agent.Id,
                            MapLaunchFailureReason(verdict.Reason, nameof(TerminationVerdict)));
                    } catch (Exception ex) {
                        LogVerdictReportFailed(ex, agent.Id);
                    }
                }
            }

            // PTY output can end before waitpid reports the child as exited.
            // Wait briefly for the process to finalize so we get a real exit code.
            await agent.Runtime.WaitForExitAsync(TimeSpan.FromSeconds(5));

            // Stop and drain transcript discovery and any owed run start before setting terminal status or
            // appending AgentRunStopped, so neither a late AgentRunHeartbeat nor AgentRunStarted follows the stop.
            try { await agent.ExitedCts.CancelAsync(); } catch { /* best-effort */ }
            if (agent.DiscoveryTask is { } discoveryTask) await discoveryTask;
            if (agent.RunStartTask is { } runStart) await runStart;

            var exitCode = agent.Runtime.ExitCode;

            var status = agent.Runtime.HasExited
                ? exitCode is null or 0 ? "Completed" : "Failed"
                : "Failed";

            // Under the lock a stop marks itself requested by, so a stop already under way keeps its report.
            bool reportsItself;
            lock (_ledgerLock) {
                reportsItself = agent.Status is not "Completed" and not "Failed" && !agent.StopRequested
                    && ClaimRunReport(agent, RunReportSent);
            }

            if (reportsItself) {
                if (!agent.Runtime.HasExited) LogOutputEndedWhileRunning(agent.Id);

                // A startup failure means the process exited before establishing
                // a real interactive session (CLI config error, auth issue, immediate
                // crash). A real session keeps producing output throughout its
                // lifetime, so the gap between CreatedAt and LastOutputAt is the
                // discriminator: tiny gap → startup failure; sustained → real session.
                //
                // We avoid agent.Status because the first output chunk flips it to
                // "Running" — a one-line error banner triggers that flip too. We
                // also avoid wall-clock since spawn: a user who types /exit shortly
                // after starting produces a short-but-real session that must not be
                // flagged as a launch failure. HasReceivedOutput guards
                // against a no-output process whose CreatedAt/LastOutputAt
                // initializers happened to straddle a long pause.
                //
                // This whole heuristic is output-stream-centric and only applies to a runtime
                // whose ReadOutputAsync yields real terminal bytes (PTY). A no-terminal runtime
                // (ACP/cursor) never has output to key off, so gate the check on
                // EmitsTerminalOutput — such a runtime is Completed/Failed purely by exit code
                // (Fix B/E), never misclassified as a startup failure just for having
                // produced no output.
                if (agent.Runtime.EmitsTerminalOutput && IsStartupFailure(agent.CreatedAt, agent.LastOutputAt, agent.HasReceivedOutput)) {
                    var output = ExtractTerminalText(agent.OutputBuffer);

                    var reason = !string.IsNullOrWhiteSpace(output)
                        ? output
                        : exitCode is null or 0
                            ? "Process exited before establishing a session"
                            : $"Process exited immediately (exit code {exitCode})";

                    status = "Failed";

                    LogStartupFailed(agent.Id, exitCode, reason);

                    // Persist the PTY tail before cleanup drops the in-memory buffer and removes the
                    // worktree, so a startup failure is diagnosable post-mortem (see FailedLaunchLog).
                    PersistFailedLaunchLog(agent, reason);

                    // A launch path that claimed the failure before killing the runtime reports it under its own reason.
                    if (!agent.IsServerSilent && Volatile.Read(ref agent.LaunchFailureVerdictReported) == 0)
                        _ = _server.LaunchFailedAsync(agent.Id, reason);
                }

                SetAgentStatus(agent, status);

                // PrivateLocal agents make no per-agent server calls (deny-all). A refused report must
                // not skip the local teardown below: that leaks the process and keeps the forwarder alive.
                if (!agent.IsServerSilent) {
                    try {
                        if (TrySendAgentStatus(agent, status, null, out var statusSend)) await statusSend;
                    } catch (Exception ex) {
                        LogCleanupStepFailed(ex, "reporting the final status", agent.Id);
                    }

                    try {
                        var stopReason = status == "Completed" ? "exited" : "failed";

                        await _server.AppendAgentRunEventAsync(agent.Id, new AgentRunStopped(stopReason, exitCode, _config.InstanceId));
                    } catch (Exception ex) {
                        LogCleanupStepFailed(ex, "recording the run's stop", agent.Id);
                    }
                }
            } else if (agent.StopRequested) {
                // The read loop ends as soon as a stop cancels it, before the stop has terminated the
                // agent and reported it; the session ends only after that report.
                try { await agent.StopSettled.Task.WaitAsync(StopSettleWait, _time); } catch (TimeoutException) { /* report what is known */ }

                SendOwedStopReport(agent);
            }

            LogAgentExited(agent.Id, exitCode);

            // For an ACP agent with a live forwarder, give the transcript a bounded chance to drain
            // BEFORE ending the session — this must NEVER pin shutdown (see
            // FinalDrainAcpTranscriptAsync's remarks); it always returns within AcpFinalDrainBudget
            // regardless of outcome. PTY agents have no AcpForwarder and take none of this path — the
            // runtime is disposed exactly where it always was, inside CleanupAgentAsync below.
            if (agent is { IsServerSilent: false, AcpForwarder: { } acpForwarder }) {
                await FinalDrainAcpTranscriptAsync(agent, acpForwarder);
            }

            // Cancel the per-agent ACP CTS unconditionally here — not only inside
            // FinalDrainAcpTranscriptAsync's own timeout branch above — so a bind/setup task that's
            // STILL in flight (the agent exited before its bind ever completed, so AcpForwarder is
            // still null and the drain step above never ran at all) observes cancellation now and can
            // abort at its liveness check (StartAcpForwardingAsync) before it ever registers a
            // binding for an agent that is finalizing right now. Runs BEFORE EndAgentSessionAsync so
            // any forwarder is fully stopped before the binding goes terminal server-side (the same
            // ordering the drain above already protects). Idempotent/harmless if already cancelled by
            // the drain step.
            if (agent.AcpCts is { } acpCts) {
                try { await acpCts.CancelAsync(); } catch { /* best-effort */ }
            }

            // Before the end: a transcript line landing behind it would reactivate the session.
            if (_recorder is { } recorder) await recorder.FinishAgentAsync(agent.Id, RecordingDrainBudget);

            // Tell the server to end the AgentSession. Claude doesn't reliably fire
            // its own session-end hook on SIGTERM/exit, so without this call the
            // session would stay "active" forever in the read model. Server-side is
            // idempotent — if claude did fire session-end first, this is a no-op.
            // Reason is read from agent.PendingEndReason so a user-initiated stop is
            // recorded as "agent_stopped" rather than "agent_exited".
            //
            // EndAgentSessionAsync retries across SignalR reconnects, so it can block
            // for the length of an outage. We must NOT let that stall local cleanup
            // (worktree/process disposal, removing the agent from _agents), so bound how
            // long we WAIT on it to EndAgentSessionBudget. The retry keeps running in the
            // background — a reconnect shortly after still lands the session-end — and a
            // genuinely long outage falls back to server-side daemon-disconnect reconcile.
            //
            // PrivateLocal agents have no server-side session to end (deny-all).
            //
            // A parked reviewer (ParkReviewerAsync got a durable Parked ack, which stamped
            // ReviewerParkedResumableReason here) skips only this hosted session-end: its Codex app-server thread has to
            // survive for a later thread/resume, and the server closes it. Every other teardown step still runs, so the
            // slot is freed exactly as a reap frees it.
            // A later ordinary stop decides under the same lock, so it either turns the keep back before this check or finds
            // the kept session here afterwards and ends it itself.
            bool kept;
            lock (_ledgerLock) {
                kept = agent.PendingEndReason == StoppedKeepingSessionReason;
                if (kept) _keptSessions[agent.Id] = agent.SessionId;
            }

            if (!agent.IsServerSilent && !kept && agent.PendingEndReason != ReviewerParkedResumableReason) {
                var endTask = _server.EndAgentSessionAsync(agent.Id, agent.PendingEndReason);

                try {
                    var result = await endTask.WaitAsync(EndAgentSessionBudget, _time, _shutdownCts.Token);

                    // The daemon doesn't track sessionId on its own (only agentId), so
                    // the server returns it in the result. Spawn what's-done locally
                    // when the server says yes.
                    if (result is { GenerateWhatsDone: true, SessionId: not null }) {
                        SpawnWhatsDoneGenerator(result.SessionId);
                    }
                } catch (TimeoutException) {
                    // Outage outlasted the budget. Don't block cleanup; the retry continues
                    // in the background (observed below so a later fault isn't unobserved).
                    LogEndSessionTimedOut(agent.Id, EndAgentSessionBudget.TotalSeconds);
                    ObserveEndSessionInBackground(endTask, agent.Id);
                } catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested) {
                    // Shutdown fired mid-wait — connection is being torn down. Server
                    // detects daemon disconnection independently. No warning needed.
                } catch (Exception ex) {
                    LogEndSessionFailed(ex, agent.Id);
                }
            }

            // Drop the reconnect re-bind registration now that EndAgentSessionAsync above has
            // (best-effort) made this binding terminal server-side — a later reconnect must not try
            // to re-bind a session that's already ended. Unconditional — NOT gated on AcpForwarder
            // having ever been set — so a binding a late/racing setup managed to register despite the
            // cancellation above (StartAcpForwardingAsync's liveness check narrows but can't fully
            // eliminate that window) still gets cleaned up here; UnregisterAcpBinding is a no-op when
            // nothing was ever registered, so this call is always safe to make unconditionally.
            _server.UnregisterAcpBinding(agent.Id);

            // Clean up worktree and unregister from server. Runs unconditionally — even
            // when end-session timed out and is still retrying in the background — so a
            // prolonged outage can never pin the agent in _agents or leak its worktree.
            await CleanupAgentAsync(agent.Id);
        } catch (Exception ex) {
            LogCleanupError(ex, agent.Id);
        } finally {
            try { await agent.ExitedCts.CancelAsync(); } catch { /* best-effort */ }
        }
    }

    /// <summary>Budget for the graceful phase of a stop — applied SEPARATELY to sending the stop and
    /// to waiting for the exit it asks for, because sending it is itself unbounded work on some
    /// runtimes (see <see cref="StopAgentCoreAsync"/>). Settable only so a test need not spend it for
    /// real; production never changes it.</summary>
    internal TimeSpan GracefulExitWait { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The sequenced stop. Routes through the
    /// processor's serial lane (accepted exactly-in-order, executed once, terminal StopExecuted outcome →
    /// CommandAck). Falls back to a direct <see cref="HandleStopAgent"/> call if the processor is absent
    /// (never happens in production — publication precedes handler wiring in the ctor).
    ///
    /// <para>The returned execution-completion task is NOT awaited — no handler awaits launch or stop
    /// execution any more. Acceptance is still answered synchronously on the pump; the stop's EXECUTION
    /// queues behind whatever the lane is already running, exactly as the shipped pump serialized it.</para></summary>
    Task HandleStopAgentV2(StopAgentV2 cmd) {
        if (Processor is { } proc) {
            var execution = proc.SubmitAsync(
                new SequencedItem(SequencedKind.Stop, cmd.Epoch, cmd.Seq, cmd.CommandId, cmd.AgentId),
                async () => {
                    await HandleStopAgent(cmd.AgentId);
                    return new CommandOutcome(CommandOutcomeKind.StopExecuted, cmd.AgentId);
                });
            _ = ObserveDetachedExecution(execution, cmd.AgentId);
            return Task.CompletedTask;
        }

        return HandleStopAgent(cmd.AgentId); // no processor — direct, as shipped
    }

    /// <summary>The UN-SEQUENCED stop command — the shape every server stop actually has (user Stop,
    /// admin stop, the registry-independent physical stop / retry-until-gone reaper), since the sequenced
    /// tuple rides only the review-flow settlement lane. Committed onto the same serial lane as
    /// launches so a stop can never overtake a launch that arrived before it, and never refused for its
    /// format.
    ///
    /// <para>No reply surface exists for this command, so every non-committed outcome is a log and
    /// nothing more: <c>Coalesced</c> means an identical stop is already queued and unstarted;
    /// <c>DroppedUnknownTarget</c> is already logged by the processor, which owns that drop; <c>Refused</c>
    /// means the daemon is tearing down, and its own teardown kills the registered children.</para></summary>
    async Task HandleUnsequencedStopAgent(string agentId) {
        var proc = SnapshotProcessorReservingInlineSlot();

        if (proc is null) {
            try { await HandleStopAgent(agentId); }
            finally { ReleaseInlineSlot(); }
            return;
        }

        var outcome = proc.SubmitUnsequenced(new UnsequencedItem(
            UnsequencedKind.Stop, agentId, UnsequencedStopPayloadKey, () => HandleStopAgent(agentId)));

        if (outcome is SubmitOutcome.Refused) LogUnsequencedStopRefused(agentId);
    }

    /// <summary>How long a reap claim waits for the per-agent delivery section before giving up on it.
    /// Sized UNDER <see cref="HeartbeatInterval"/> on purpose: a delivery parked longer than this leaves
    /// at most one claim waiter alive per agent, instead of accumulating one per tick for as long as the
    /// parked write lasts. Settable only so a test need not spend a real heartbeat proving the timeout
    /// arms behave; production never changes it.
    ///
    /// <para>Note it is SHORTER than a delivery's own worst-case in-section time (the borrowed-snapshot
    /// refresh is budgeted 30s), so the unfenced timeout arm fires against healthy deliveries too — by
    /// design, and handled by <see cref="DeliverInputAsync"/>'s pre-write re-read of the claim latch
    /// rather than by inflating this wait, which would only restore the deadlock it exists to
    /// prevent.</para></summary>
    internal TimeSpan ReapClaimGateWait { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>How long a mid-band lifetime candidate (past <see cref="DaemonConfig.ReviewerMaxLifetime"/>,
    /// under the hard ceiling, no turn held) must have been quiet before selection. One heartbeat:
    /// long enough for a just-delivered round's asynchronous busy signal to land, short enough that
    /// a genuinely between-rounds reviewer is reaped on the next sweep.</summary>
    internal TimeSpan LifetimeReapQuietWindow { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Execute one selected reap: claim it under the per-agent fence, and stop the agent only
    /// if the claim was WON. Fire-and-forget from the heartbeat, so it contains its own faults —
    /// <see cref="StopAgentCoreAsync"/> already swallows the stop's, leaving only the gate wait.</summary>
    async Task ReapReviewerAsync(ReapCandidate candidate) {
        try {
            if (!await TryClaimReapAsync(candidate, _shutdownCts.Token)) return;

            await StopClaimedReapAsync(candidate);
        } catch (Exception ex) {
            LogReapFailed(ex, candidate.Id, candidate.Reason);
        }
    }

    /// <summary>PARK a resumable reviewer instead of reaping it — free its daemon slot
    /// while keeping its Codex app-server thread alive for a later <c>thread/resume</c> (B4). Mirrors
    /// <see cref="ReapReviewerAsync"/>'s claim fence, then, on a DURABLE-park ack, takes the same local
    /// teardown a reap does (<see cref="StopClaimedReapAsync"/> → stop process, unregister, free slot)
    /// MINUS the hosted <c>EndAgentSession</c> emission: <see cref="FinalizeAgentRunAsync"/> suppresses
    /// that when <see cref="AgentInstance.PendingEndReason"/> is <see cref="ReviewerParkedResumableReason"/>,
    /// because the server's B5 close authority owns the eventual close and a resume needs the thread
    /// intact. Fire-and-forget from the heartbeat, so — like <see cref="ReapReviewerAsync"/> — it
    /// contains its own faults, and it never strands <see cref="AgentInstance.ParkAttemptInFlight"/>.
    ///
    /// <para>Three-way on the ack (<see cref="ServerConnection.ReportParticipantParkedAsync"/> never
    /// throws): <see cref="ParkAck.Parked"/> completes the park teardown (session-end suppressed);
    /// <see cref="ParkAck.Rejected"/> keeps the won claim but restores a normal end reason and ends the
    /// reviewer through the same stop path (so a refused park is cleaned up, never left dangling — and
    /// NOT re-claimed, which could now abort on activity and strand it); <see cref="ParkAck.Ambiguous"/>
    /// tears down NOTHING and RESTORES the pre-attempt state (releasing the reap latch the claim took —
    /// the one park-specific exception to <see cref="AgentInstance.ReapClaimed"/> being write-once,
    /// since a claim that neither parks nor reaps must not condemn a live agent) so the next sweep
    /// re-selects and retries.</para></summary>
    async Task ParkReviewerAsync(ReapCandidate candidate, CancellationToken ct) {
        var a = candidate.Agent;

        // One park attempt at a time per agent (a sweep skips an agent already parking); reset on an
        // ambiguous ack / lost claim / fault below so a later sweep can retry.
        a.ParkAttemptInFlight = true;
        try {
            // Claim/revalidate under the per-agent fence EXACTLY as the reap path does: incarnation +
            // status + the activity generation captured at selection (FencedOnActivity: true — a
            // delivery since selection has advanced the seq and the park aborts here). A lost claim
            // tears down nothing; clear the guard so the next sweep can retry.
            if (!await TryClaimReapAsync(candidate, ct)) {
                a.ParkAttemptInFlight = false;

                return;
            }

            // The canonical session id the server keys the park (and a later resume) on: the app-server
            // thread id, exposed by the runtime's IAcpTranscriptSource facet.
            var canonicalSessionId = (a.Runtime as IAcpTranscriptSource)?.AcpSessionId ?? "";

            // Never throws: a transport error / timeout / unknown-method folds to Ambiguous rather than a
            // false Rejected, so an uncertain reply never triggers a destructive teardown.
            var ack = await _server.ReportParticipantParkedAsync(
                a.Id, canonicalSessionId, ReviewerParkedResumableReason, ct);

            switch (ack) {
                case ParkAck.Parked:
                    // Durable park acked. Stamp ReviewerParkedResumableReason NOW — this is the
                    // authoritative set (the claim deliberately left a neutral default so a child-exit
                    // during the ack await above could not suppress an unconfirmed park; see
                    // TryLatchClaim). It both attributes the teardown AND drives FinalizeAgentRunAsync to
                    // SUPPRESS the hosted session-end so the thread survives — and it is set strictly
                    // before StopClaimedReapAsync below, whose stop is what triggers finalization.
                    // Complete every other local-teardown step through the shared stop path.
                    a.PendingEndReason = ReviewerParkedResumableReason;
                    LogReviewerParked(a.Id, canonicalSessionId);
                    await StopClaimedReapAsync(candidate);
                    break;

                case ParkAck.Rejected:
                    // The server refused the park (e.g. a terminal close already won). End the reviewer
                    // normally instead of leaving it dangling: keep the won claim, but restore a normal
                    // end reason so FinalizeAgentRunAsync's session-end FIRES (it is suppressed only for
                    // the park reason), then run the same stop path.
                    a.PendingEndReason = ReviewerParkRejectedReason;
                    LogReviewerParkRejected(a.Id);
                    await StopClaimedReapAsync(candidate);
                    break;

                case ParkAck.Ambiguous:
                    // No definite reply. Tear down NOTHING; restore the pre-attempt state so the next
                    // sweep re-selects and re-claims. Order matters: clear the reap-reason stamp and
                    // RELEASE the reap latch (so the retry's claim can win) BEFORE clearing the in-flight
                    // guard LAST, so no concurrent sweep re-selects a half-restored agent.
                    a.PendingEndReason = "agent_exited";
                    Interlocked.Exchange(ref a.ReapClaimed, 0);
                    LogReviewerParkAmbiguous(a.Id);
                    a.ParkAttemptInFlight = false;
                    break;
            }
        } catch (Exception ex) {
            // Fire-and-forget from the heartbeat (matching ReapReviewerAsync): contain the fault, and
            // NEVER strand the in-flight guard on an unexpected throw.
            a.ParkAttemptInFlight = false;
            LogParkFailed(ex, candidate.Id, candidate.Reason);
        }
    }

    /// <summary>The server's stop for a relaunch into the same session, on the lane every server stop takes.</summary>
    async Task HandleStopAgentKeepingSession(StopAgentKeepingSessionCommand cmd) {
        if (string.IsNullOrEmpty(cmd.AgentId)) {
            LogKeepingStopWithoutAgent();
            return;
        }

        var proc = SnapshotProcessorReservingInlineSlot();

        if (proc is null) {
            try { await StopKeepingSessionAsync(cmd.AgentId); }
            finally { ReleaseInlineSlot(); }
            return;
        }

        var outcome = proc.SubmitUnsequenced(new UnsequencedItem(
            UnsequencedKind.Stop, cmd.AgentId, UnsequencedKeepingStopPayloadKey, () => StopKeepingSessionAsync(cmd.AgentId)));

        if (outcome is SubmitOutcome.Refused) LogUnsequencedStopRefused(cmd.AgentId);
    }

    /// <summary>An ordinary stop that sends no <c>EndAgentSession</c>, so the server can claim the session for a resume;
    /// the worktree a group holds outlives the agent as it does for any stop. Only a vendor that resumes in place keeps it:
    /// any other would leave an active session nothing can continue. An end a stop or reap already decided stands.</summary>
    Task StopKeepingSessionAsync(string? agentId) {
        if (string.IsNullOrEmpty(agentId)) {
            LogKeepingStopWithoutAgent();
            return Task.CompletedTask;
        }

        return HandleStopAgent(agentId, keepSession: true);
    }

    /// <summary>Marks a session, keyed by its canonical id, as kept for the named agent's relaunch, and asks the
    /// <c>kcap watch</c> recording it to stop without an end of its own.</summary>
    internal Action<string, string> RequestSessionWatcherStop { get; set; }

    /// <summary>Agents whose kept session the finalizer let go without an end, to the session they ran.</summary>
    readonly ConcurrentDictionary<string, string?> _keptSessions = new(StringComparer.Ordinal);

    /// <summary>A later ordinary stop of an agent whose session was kept ends that session, unless an agent on this daemon
    /// has resumed it since. Started, not awaited: the end retries across reconnects and must not hold the lane.</summary>
    void EndKeptSession(string agentId) {
        string? sessionId;
        lock (_ledgerLock) {
            if (!_keptSessions.TryRemove(agentId, out sessionId)) return;
        }

        if (sessionId is not null && SessionId.Parse(SessionIds.Canonical(sessionId)) is { } session && HostsSession(session)) return;

        ObserveEndSessionInBackground(_server.EndAgentSessionAsync(agentId, "agent_stopped"), agentId);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Asking the watcher of agent {AgentId}'s kept session to stop failed")]
    partial void LogSessionWatcherStopFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "StopAgentKeepingSession named no agent; ignored")]
    partial void LogKeepingStopWithoutAgent();

    /// <summary>The stop half of a WON claim, split out from <see cref="ReapReviewerAsync"/> so the
    /// re-check below is independently testable. <see cref="HandleStopAgent"/> re-resolves
    /// <paramref name="candidate"/>'s id from <c>_agents</c> rather than taking the claimed instance
    /// directly, so a relaunch that reused the id between the claim and this call would stop the FRESH
    /// incarnation on the claimed one's evidence. Unreachable today — ids are unique per launch — but
    /// this makes it structural rather than assumed: re-validate the map entry is still the claimed
    /// instance immediately before handing off, and abort (same "agent_gone" cause as the claim's own
    /// incarnation check) on mismatch instead of stopping whatever now answers to the id.</summary>
    async Task StopClaimedReapAsync(ReapCandidate candidate) {
        if (!_agents.TryGetValue(candidate.Id, out var current) || !ReferenceEquals(current, candidate.Agent)) {
            LogReapAborted(candidate.Id, candidate.Reason, "agent_gone");
            return;
        }

        await HandleStopAgent(candidate.Id);
    }

    /// <summary>The atomic reap claim. Runs inside
    /// <see cref="AgentInstance.BorrowedSnapshotGate"/> — the same per-agent section every
    /// <see cref="DeliverInputAsync"/> delivery holds across its clock advance — so the claim and a
    /// delivery are mutually exclusive and exactly one of them wins.
    ///
    /// <para>Rechecking "immediately before" the stop would NOT do: selection is a snapshot, and any
    /// recheck outside the section leaves a recheck-to-stop window in which a delivery lands and the
    /// reviewer is torn down under an in-flight round anyway. Inside the section the two orders are
    /// both terminal: a delivery that got here first has already advanced
    /// <see cref="AgentActivityClock.ActivitySeq"/> past the captured generation and this returns false;
    /// a claim that got here first sets <see cref="AgentInstance.ReapClaimed"/> and the delivery
    /// refuses. A delivery that arrives after a won claim loses NORMALLY — nothing is delivered, so the
    /// round's own dispatch fails and the server heals it on resubmit.</para>
    ///
    /// <para>Scope, stated honestly: this fences the IDLE and WEDGE rules only. The absolute
    /// <see cref="DaemonConfig.ReviewerMaxLifetime"/> cap carries
    /// <see cref="ReapCandidate.FencedOnActivity"/> false and reaps regardless of activity, unchanged —
    /// it takes the section when it can (so incarnation is revalidated the same way), but it is never
    /// DEFERRABLE by it; see the timeout arm below.</para>
    ///
    /// <para><b>The gate wait is bounded, and that is a correctness requirement, not hygiene.</b> A
    /// delivery holds the section across a raw <c>write(2)</c> to the pty master
    /// (<c>UnixPtyProcess.WriteAsync</c>, no timeout, not cancellable), which parks indefinitely if the
    /// child has stopped draining its stdin. An unbounded wait here is therefore a circular wait: the
    /// reap that would SIGTERM/SIGKILL the child — the only thing that unblocks that write — would be
    /// queued behind the write itself. Before this fence existed the reap was unconditional and broke
    /// the cycle by construction; the two arms below restore that property deliberately.</para></summary>
    async Task<bool> TryClaimReapAsync(ReapCandidate candidate, CancellationToken ct) {
        var agent = candidate.Agent;
        bool entered;

        try {
            entered = await agent.BorrowedSnapshotGate.WaitAsync(ReapClaimGateWait, ct);
        } catch (OperationCanceledException) {
            return false; // the caller gave up: daemon teardown kills the registered children itself
        }

        if (!entered) {
            // The section is held by a delivery that is not finishing. The two rules answer this
            // OPPOSITELY, and the asymmetry is the whole point:
            //
            //   FENCED (idle/wedge) — an in-progress delivery IS activity, so "nothing has happened"
            //   is already false and there is nothing to reclaim. Give up; the next heartbeat re-selects
            //   from a fresh snapshot. (The wait is sized under the heartbeat period so at most one
            //   claim waiter per agent is alive at a time, rather than one accumulating per tick.)
            //
            //   UNFENCED (absolute lifetime) — must not be deferrable by ANY amount of traffic, least
            //   of all by a delivery that may never complete. It claims lock-free and proceeds to the
            //   terminate, which is what releases a parked write (SIGKILL closes the slave and the
            //   write returns EIO). That reachability is NOT free: StopAgentCoreAsync's graceful "/exit"
            //   send goes to the same fd and had to be bounded before terminate could be relied on —
            //   see the bound there, which this arm depends on.
            if (candidate.FencedOnActivity) {
                LogReapAborted(candidate.Id, candidate.Reason, "delivery_in_progress");
                return false;
            }

            return TryClaimUnfencedReapWithoutSection(candidate);
        }

        try {
            // Incarnation, not just membership: an id can be republished by a relaunch, and reaping the
            // fresh incarnation on its predecessor's evidence is the same class of mistake as reaping on
            // a stale generation.
            if (!_agents.TryGetValue(candidate.Id, out var current) || !ReferenceEquals(current, agent)) {
                LogReapAborted(candidate.Id, candidate.Reason, "agent_gone");
                return false;
            }

            // A stop from any other source (server, local socket) flips the status first; the reviewer
            // is already on its way down and must not be stopped twice.
            if (agent.Status != "Running") {
                LogReapAborted(candidate.Id, candidate.Reason, "not_running");
                return false;
            }

            // One read for both the fence and the log below, so the age/idle an operator sees is the
            // state the decision was actually made on rather than a re-sample taken after it.
            var clock = agent.ActivityClock.Snapshot();

            // THE fence. The clock is monotonic, so any difference is an advance: something happened
            // to this agent after it was selected, which falsifies the idle/wedge claim outright. The
            // comparison is against the generation captured at selection — never a freshly re-derived
            // idle/threshold check, which would just re-run the same snapshot decision one moment later
            // and answer the same way.
            if (candidate.FencedOnActivity && clock.ActivitySeq != candidate.ActivityGeneration) {
                LogReapAbortedOnActivity(candidate.Id, candidate.Reason, candidate.ActivityGeneration, clock.ActivitySeq);
                return false;
            }

            // Claimed LAST, after every validation: an aborted reap must leave the latch clear. The CAS
            // (not a plain assignment) is what makes this single claim shared with the un-sectioned path
            // above, which by definition cannot be holding this gate.
            if (!TryLatchClaim(candidate)) return false;

            // Logged off the SAME clock the decision was made from — CreatedAt/LastOutputAt would
            // misreport an ACP reviewer's idle time as frozen since launch.
            _logger.LogInformation(
                "Reaping review-flow reviewer {AgentId} ({Reason}); age {AgeHours:F1}h, idle {IdleHours:F1}h",
                candidate.Id, candidate.Reason,
                TimeSpan.FromMilliseconds(clock.AgeMs).TotalHours,
                TimeSpan.FromMilliseconds(clock.IdleForMs).TotalHours);

            return true;
        } finally {
            agent.BorrowedSnapshotGate.Release();
        }
    }

    /// <summary>The absolute-lifetime claim when <see cref="AgentInstance.BorrowedSnapshotGate"/> could
    /// not be taken in time. Deliberately does everything the sectioned path does EXCEPT hold the
    /// section and re-read the activity generation — this rule never aborts on activity, so the seq is
    /// not evidence it needs, and the section is exactly what is unavailable. Incarnation is still
    /// proven (a relaunch under the same id must not be killed on its predecessor's age) and the claim
    /// is still single-flight, because both paths CAS the same latch.
    ///
    /// <para>It races a delivery by construction, and the delivery it races is NOT necessarily a
    /// wedged one. The section is legitimately held past this wait by healthy work — the borrowed-
    /// snapshot refresh alone is budgeted 30s — so this claim can fire against an in-flight, entirely
    /// well-behaved delivery. That is why <see cref="DeliverInputAsync"/> re-reads the latch immediately
    /// before its write instead of only on entry: a healthy delivery must ABORT there rather than
    /// complete into a condemned agent. The genuinely parked case resolves differently — the write is
    /// released by the terminate this claim leads to (which is reachable only because
    /// <see cref="StopAgentCoreAsync"/>'s graceful send is bounded), and fails.</para>
    ///
    /// <para>Either way nothing advances the clock and nothing is reported, so the round fails and the
    /// server heals it on resubmit.</para></summary>
    bool TryClaimUnfencedReapWithoutSection(ReapCandidate candidate) {
        var agent = candidate.Agent;

        if (!_agents.TryGetValue(candidate.Id, out var current) || !ReferenceEquals(current, agent)) {
            LogReapAborted(candidate.Id, candidate.Reason, "agent_gone");
            return false;
        }

        if (agent.Status != "Running") {
            LogReapAborted(candidate.Id, candidate.Reason, "not_running");
            return false;
        }

        if (!TryLatchClaim(candidate)) return false;

        LogUnsectionedReapClaim(candidate.Id, candidate.Reason, ReapClaimGateWait.TotalSeconds);

        return true;
    }

    /// <summary>The single-flight claim both paths share. 0→1 or nothing.</summary>
    bool TryLatchClaim(ReapCandidate candidate) {
        if (Interlocked.CompareExchange(ref candidate.Agent.ReapClaimed, 1, 0) != 0) {
            // Debug, unlike its sibling aborts: losing this CAS is a benign internal collision (another
            // sweep or the other claim path got there first and the agent IS being reaped), not an
            // operational event — but it must not be silent either, or the one abort an operator cannot
            // see is the one that fires when two paths disagree.
            LogReapAlreadyClaimed(candidate.Id, candidate.Reason);
            return false;
        }

        // A PARK candidate must NOT stamp its suppress reason
        // (ReviewerParkedResumableReason) here at claim time. The claim happens BEFORE ParkReviewerAsync
        // awaits the park ack, and FinalizeAgentRunAsync suppresses the hosted session-end whenever it
        // sees that exact reason — so if the reviewer's app-server child exits DURING the ack await, the
        // finalizer would suppress the session-end for a park that was never confirmed, orphaning the
        // ledger row (neither durably parked nor cleanly closed). Stamp the neutral default instead;
        // ParkReviewerAsync applies ReviewerParkedResumableReason itself, but only on a definite
        // ParkAck.Parked and immediately before the stop that drives finalization (an unconfirmed park is
        // not a park — a mid-await exit must end the session normally). Reap candidates are unchanged.
        candidate.Agent.PendingEndReason = candidate.Park ? "agent_exited" : candidate.Reason;

        return true;
    }

    /// <summary>The shared stop executor: graceful <c>/exit</c> then terminate (via
    /// <see cref="StopAgentCoreAsync"/>), or a PID-record fallback for an id this incarnation never
    /// registered. Reached from three kinds of caller: the un-sequenced <c>StopAgent</c> lane item, the
    /// sequenced <see cref="HandleStopAgentV2"/> lane item, and purely-internal daemon-side reaping
    /// (heartbeat reviewer-TTL/idle reaping, stuck-Starting reaping) that never touches the wire at all.
    /// The internal callers deliberately bypass the lane: they already run off-pump and are
    /// concurrency-safe via the per-agent single-flight teardown latch, and routing them through the lane
    /// would let a parked consent prompt delay reviewer reaping — the exact inversion of its purpose.</summary>
    internal async Task HandleStopAgent(string agentId, bool keepSession = false) {
        if (_attachments?.Stop(agentId) == true) return;

        if (!_agents.TryGetValue(agentId, out var agent)) {
            if (!keepSession) EndKeptSession(agentId);

            // An agent a restart left resuming or interrupted has only its ledger entry; a private one is
            // never the server's to stop. One whose resume published since the miss is stopped as live.
            var discard = TryReadLedger(agentId) is { Launch.IsPrivate: false } ? DiscardResumeEntry(agentId) : default;

            if (discard.Live is not { } late) {
                // No in-memory agent: this may be a survivor of a prior daemon incarnation the server is
                // still trying to stop. Fall back to the PID record: reap by exact identity if a matching
                // live process is still there.
                var gone = await TryStopByPidRecordAsync(agentId);

                // A survivor that would not die may still be working in the worktree.
                if (gone && discard is { LeavesResourcesToStop: true, Entry: { } entry }) await RemoveDiscardedResourcesAsync(entry);

                return;
            }

            agent = late;
        }

        // Defence-in-depth: a --private agent is invisible to the server (unregistered, not in
        // LiveAgentIds), so never act on a server-origin command for one even if its id leaks.
        // The local-socket path (HandleLocalStopAsync) deliberately bypasses this — that request
        // comes from the owner of the 0600 socket, not from the server.
        if (agent.IsPrivate) return;

        await StopAgentCoreAsync(agent, keepSession);
    }

    /// <summary>Test-only: awaited inside <see cref="DeliverInputAsync"/>'s section in the window between
    /// its slow pre-write steps (the borrowed-snapshot refresh, attachment downloads) and its
    /// pre-write re-read of the reap-claim latch — i.e. exactly where a reaper's un-sectioned claim
    /// lands in production, since that refresh is budgeted LONGER than the claim's gate wait. A test
    /// occupies that window to prove the delivery aborts there; null in production (one null check).
    ///
    /// <para>The seam exists because the window cannot otherwise be entered deterministically: parking
    /// the refresh itself only proves the refresh's own failure path, which returns before this point.
    /// Same shape and rationale as <see cref="StopGateAfterSnapshotHookForTest"/> below.</para></summary>
    internal Func<Task>? SendInputBeforeWriteHookForTest;

    /// <summary>Test-only: invoked ONCE inside <see cref="StopAgentCoreAsync"/> immediately AFTER the
    /// suppress-Completed snapshot and BEFORE the Completed send, so a test can publish a verdict in
    /// exactly that TOCTOU window and prove the pre-send re-check suppresses it. Null in
    /// production (a single null check, no behavioural effect).</summary>
    internal Action? StopGateAfterSnapshotHookForTest;

    /// <summary>
    /// The stop itself, with no caller-authorisation policy: graceful /exit, then terminate.
    /// Server-origin stops reach this through <see cref="HandleStopAgent"/> (which refuses
    /// private agents); local-socket stops call it directly. Returns true once
    /// <c>agent.Runtime.HasExited</c> confirms the process is actually gone after
    /// <see cref="IHostedAgentRuntime.TerminateAsync"/>; false if that confirmation never lands
    /// or any step above throws.
    /// </summary>
    /// <param name="leavesAKeep">The stop is a failed resume's retire, which must not turn back a keep the server asked for
    /// meanwhile.</param>
    async Task<bool> StopAgentCoreAsync(AgentInstance agent, bool keepSession = false, bool leavesAKeep = false) {
        var agentId = agent.Id;
        var endKept = false;
        var     keeping     = false;
        string? keptSession = null;
        IAsyncDisposable? readinessLease;
        // Probed outside the lock: availability can look for the vendor's binary.
        var keeps   = keepSession && ResumesInPlace(agent.Vendor);

        // A resume still being judged ends like any stopped agent; a shutdown's own resume mark stays.
        lock (_ledgerLock) {
            if (agent.StopsInFlight++ == 0) agent.StopAttempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (keepSession) {
                // The server relaunches a kept agent itself, so no later daemon may resume it from its entry.
                if (keeps && !agent.StopRequested && agent.PendingEndReason == "agent_exited") {
                    agent.PendingEndReason = StoppedKeepingSessionReason;
                    agent.StopDetail       = KeptSessionStopDetail;
                    DeleteLedger(agentId);
                    keeping     = true;
                    keptSession = SessionIds.Canonical(agent.SessionId);
                }
            } else if (leavesAKeep) {
                // A keep stands, whether still on its way down or already let go.
            } else if (_keptSessions.ContainsKey(agentId)) {
                // Any other stop ends a kept session: after the finalizer let it go, here; before, by turning the keep back.
                endKept = true;
            } else if (agent.PendingEndReason == StoppedKeepingSessionReason) {
                agent.PendingEndReason = "agent_exited";
                if (agent.StopDetail == KeptSessionStopDetail) agent.StopDetail = null;
            }

            agent.StopRequested = true;
            if (!_shutdownCts.IsCancellationRequested) agent.ResumePending = false;
            readinessLease       = agent.ReadinessLease;
            agent.ReadinessLease = null;
        }

        if (readinessLease is not null) await ReleaseReadinessLeaseAsync(readinessLease, agentId);

        if (endKept) EndKeptSession(agentId);

        // Before the agent goes: a watcher that saw its parent exit first would post parent_exited, and until its next
        // parent check it tails the transcript the relaunched agent writes.
        if (keptSession is not null) {
            try { RequestSessionWatcherStop(keptSession, agentId); }
            catch (Exception ex) { LogSessionWatcherStopFailed(ex, agentId); }
        }

        try {
            LogStopping(agentId);

            // StopAgentCoreAsync is the single funnel for every stop trigger —
            // server StopAgent/StopAgentV2, a local-socket stop, AND the heartbeat's own
            // TTL/idle/stuck-Starting reap sweep (HandleStopAgent's doc lists all three) — and any
            // of them can race the finalizer having ALREADY reported a launch-window verdict (a
            // reviewer that trips a containment tripwire is a plausible TTL/idle-reap candidate on
            // the very same heartbeat tick). A published verdict has already forced terminal
            // "Failed" and told the server via LaunchFailedAsync; a non-failure "Completed"
            // transition here would clear the FailureReason that call just set server-side.
            //
            // Two independent reads, ORed, because the verdict is PUBLISHED at reap-claim time
            // (TryStartReap) strictly before the finalizer's report runs — a same-tick sweep could
            // otherwise read LaunchFailureVerdictReported in the instant BEFORE that CAS flips it
            // and still emit the non-failure transition. Reading the runtime's own Verdict closes
            // that window: it is suppressed the moment the verdict exists, not only once it has
            // been reported. Post-window (ReapedInsideLaunchWindow == false) leaves both reads
            // false, preserving the byte-identical teardown for that case. Gated on these two
            // signals specifically, not `Status == "Failed"` — an unrelated Failed state must not
            // by itself block a legitimate Completed transition.
            var suppressCompleted = VerdictForbidsNonFailureStatus(agent);

            // Test seam: lets a test publish a verdict in the TOCTOU window between this snapshot and
            // the Completed send below. No-op in production.
            StopGateAfterSnapshotHookForTest?.Invoke();

            // The server hears of the stop only once termination is confirmed or refuted, below. An
            // unregistered agent has no server-side row.
            if (!agent.IsServerSilent) ClaimRunReport(agent, RunReportOwedByStop);

            if (!suppressCompleted) MarkStopping(agent);
            // Mark this as a user-initiated stop so the read-loop's finally-block
            // EndAgentSessionAsync call uses "agent_stopped" if it ends up being
            // the only successful call (e.g., transient SignalR failure here).
            // But PRESERVE a backstop reason the heartbeat already stamped
            // (reviewer_ttl_expired / reviewer_idle_expired) — only overwrite the "agent_exited"
            // default, so server-side attribution can tell a TTL/idle reap from a user stop.
            if (agent.PendingEndReason == "agent_exited") {
                agent.PendingEndReason = "agent_stopped";
                agent.StopDetail ??= "agent_stopped";
            }

            // Try a graceful stop first, so the agent fires its own session-end hook; fall through to terminate.
            //
            // Both the request and the wait are bounded. A PTY graceful stop writes "/exit" with an uncancellable
            // write(2), which parks forever against a child that stopped reading, and only TerminateAsync below
            // ends that wedge; the reviewer reaper depends on reaching it. No legitimate graceful path takes
            // longer than the bound.
            //
            // Inside the try: RequestGracefulStopAsync can throw synchronously, and escaping to the outer catch
            // would skip terminate and leave a reaped reviewer a permanent zombie.
            // A shutdown stop has the supervisor's exit budget to fit in, not a user's patience.
            var shuttingDown = _shutdownCts.IsCancellationRequested;
            Task graceful = Task.CompletedTask;

            // Still launching, the agent has no session for a graceful exit to save, and the window would hold the lane: not yet
            // registered, or registered with its first turn held for a source claim that has not settled.
            var handshaking = !shuttingDown && !keeping && !agent.IsPrivate
                           && (!agent.Registration.IsCompleted || (agent.Runtime.RequiresSourceClaimBeforeFirstTurn && agent.TranscriptBound is null));

            try {
                if (shuttingDown) {
                    await AwaitGracefulExitAsync(agent, ShutdownStopGrace, CancellationToken.None);
                } else if (!handshaking) {
                    graceful = agent.Runtime.RequestGracefulStopAsync();
                    await graceful.WaitAsync(GracefulExitWait, _time);
                    await agent.Runtime.WaitForExitAsync(GracefulExitWait);
                }
            } catch (TimeoutException ex) {
                // WaitAsync abandons the send rather than cancelling it (nothing CAN cancel it), so the
                // abandoned task is observed separately — it completes on its own once the terminate
                // below releases the write.
                ObserveAbandonedGracefulStop(graceful, agentId);
                LogGracefulExitFailed(ex, agentId);
            } catch (Exception ex) {
                LogGracefulExitFailed(ex, agentId);
            }

            // PTY WaitForExitAsync(timeout) returns silently when the timeout elapses,
            // so a graceful-exit *timeout* doesn't throw. Check HasExited explicitly
            // so we can tell from logs whether the graceful path is actually working
            // in production or if this vendor's CLI is consistently being SIGTERMed instead.
            if (handshaking) {
                LogStoppedWhileLaunching(agentId);
            } else if (!agent.Runtime.HasExited) {
                LogGracefulExitTimedOut(agentId, (shuttingDown ? ShutdownStopGrace : GracefulExitWait).TotalSeconds, agent.Vendor);
            }

            // Cancel the read loop and terminate the process. We deliberately do NOT end
            // the AgentSession here: EndAgentSessionAsync now retries across SignalR
            // reconnects (so it can block while a dropped connection recovers), and a
            // user-initiated stop must not wait on that. Cancelling ReadCts unblocks the
            // read loop, whose finally block runs FinalizeAgentRunAsync once the process
            // exits — that ends the session (with retry) using agent.PendingEndReason
            // ("agent_stopped") and spawns the what's-done generator if the server asks.
            // So session-end is reliable as the post-exit backstop without delaying
            // teardown, and is idempotent: if claude already fired its own session-end
            // during the graceful window above, the backstop call is a server-side no-op.
            await agent.ReadCts.CancelAsync();
            await agent.Runtime.TerminateAsync(shuttingDown ? ShutdownTerminateGrace : StopTerminateGrace);

            // TerminateAsync's SIGKILL is followed by a single non-blocking waitpid, so the
            // child is usually not reaped yet; poll briefly before calling the stop a failure.
            if (!agent.Runtime.HasExited) await agent.Runtime.WaitForExitAsync(StopExitPoll);

            return agent.Runtime.HasExited;
        } catch (Exception ex) {
            LogStopError(ex, agentId);

            return false;
        } finally {
            // The last stop to settle reports what it found, a stop that threw included. Decided and claimed
            // under the lock that registers a stop, so no stop already under way is missed.
            var shown = agent.ShownStatus;
            bool last, claimed;
            TaskCompletionSource attempt;
            lock (_ledgerLock) {
                // A kept agent that survived its stop has lost its watcher, so its session would stay open unrecorded: the
                // keep falls back to an ordinary stop, whose end the daemon posts once the agent goes.
                if (keeping && !agent.Runtime.HasExited && agent.PendingEndReason == StoppedKeepingSessionReason) {
                    agent.PendingEndReason = "agent_stopped";
                    agent.StopDetail       = "agent_stopped";
                }

                last    = --agent.StopsInFlight == 0;
                claimed = last && ClaimOwedStopReport(agent);
                attempt = agent.StopAttempt;
            }
            if (claimed) SendStopReport(agent);
            if (last) {
                agent.StopSettled.TrySetResult();
                attempt.TrySetResult();
            }
            if (agent.ShownStatus != shown) _statusNotifier.Pulse();
        }
    }

    static readonly TimeSpan ReadinessLeaseReleaseWait = TimeSpan.FromSeconds(5);

    async Task ReleaseReadinessLeaseAsync(IAsyncDisposable lease, string agentId) {
        try {
            await lease.DisposeAsync().AsTask().WaitAsync(ReadinessLeaseReleaseWait, _time);
        } catch (Exception ex) {
            LogReadinessLeaseReleaseFailed(ex, agentId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Releasing agent {AgentId}'s source lease at its stop did not complete")]
    partial void LogReadinessLeaseReleaseFailed(Exception ex, string agentId);

    internal const int RunReportUnclaimed  = 0;
    internal const int RunReportOwedByStop = 1;
    internal const int RunReportSent       = 2;

    static bool ClaimRunReport(AgentInstance agent, int claim) =>
        Interlocked.CompareExchange(ref agent.RunReport, claim, RunReportUnclaimed) == RunReportUnclaimed;

    static readonly TimeSpan StopTerminateGrace = TimeSpan.FromSeconds(10);
    static readonly TimeSpan StopExitPoll       = TimeSpan.FromSeconds(2);

    /// <summary>How long the finalizer waits for a stop still terminating: longer than the slowest stop
    /// (the graceful send and exit waits, the terminate grace and the post-kill poll), so only a stop
    /// that hangs is reported for it.</summary>
    TimeSpan StopSettleWait => 2 * GracefulExitWait + StopTerminateGrace + StopExitPoll + TimeSpan.FromSeconds(10);

    /// <summary>The report a stop owes the server, sent at most once: Completed and a user stop when the
    /// agent is confirmed gone, Failed when it is not, since a live agent must never read as stopped. A
    /// published launch-failure verdict has already reported Failed, so only the stop event follows it.
    /// The finalizer sends it only when a stop stalled past its wait. The sends are started, not awaited:
    /// a stop must not wait on a hub that is reconnecting, and starting them before the stop settles is
    /// what orders them ahead of the session's end.</summary>
    void SendOwedStopReport(AgentInstance agent) {
        if (ClaimOwedStopReport(agent)) SendStopReport(agent);
    }

    static bool ClaimOwedStopReport(AgentInstance agent) =>
        Interlocked.CompareExchange(ref agent.RunReport, RunReportSent, RunReportOwedByStop) == RunReportOwedByStop;

    void SendStopReport(AgentInstance agent) {
        lock (agent.StatusSendGate) SendStopReportGated(agent);
    }

    void SendStopReportGated(AgentInstance agent) {
        var gone = agent.Runtime.HasExited;
        if (!gone) {
            LogStopUnconfirmed(agent.Id);
            SetAgentStatus(agent, "Failed");
            TrySendAgentStatus(agent, "Failed", null, out _);
        } else if (!VerdictForbidsNonFailureStatus(agent)) {
            TrySendAgentStatus(agent, "Completed", null, out _);
        }

        _ = _server.AppendAgentRunEventAsync(agent.Id, new AgentRunStopped(gone ? "user" : "failed", null, _config.InstanceId));
    }

    /// <summary>Observes an abandoned graceful-stop send (see <see cref="StopAgentCoreAsync"/>) so its
    /// eventual completion — or fault, once the terminate releases whatever it was parked on — is not
    /// an unobserved task exception.</summary>
    void ObserveAbandonedGracefulStop(Task graceful, string agentId) =>
        _ = graceful.ContinueWith(
            t => LogGracefulExitFailed(t.Exception!.GetBaseException(), agentId),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    /// <summary>
    /// Observes a background EndAgentSession retry that outlived the finalize budget so a
    /// later fault isn't an unobserved task exception. Success and shutdown-cancellation
    /// are intentionally ignored; only a genuine fault is logged.
    /// </summary>
    void ObserveEndSessionInBackground(Task<EndAgentSessionResult> endTask, string agentId) =>
        _ = endTask.ContinueWith(
            t => LogEndSessionFailed(t.Exception!.GetBaseException(), agentId),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );

    /// <summary>
    /// Spawns <c>kcap generate-whats-done {sessionId}</c> as a detached process.
    /// Used when the daemon-driven session-end path supplants claude's own session-end
    /// hook — claude normally spawns this generator from its CLI session-end handler,
    /// but when claude crashed or was killed before firing session-end the daemon has
    /// to do it instead. Best-effort: failure is logged but doesn't block other
    /// cleanup, and a missing kcap binary just means no what's-done summary.
    /// </summary>
    void SpawnWhatsDoneGenerator(string sessionId) {
        try {
            var psi = new ProcessStartInfo(_config.CapacitorPath) {
                RedirectStandardOutput = true,
                RedirectStandardInput  = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
                CreateNoWindow         = true,
                Environment = {
                    [ConfigRoot.ConfigDirEnvVar] = _config.ConfigRoot.Directory
                }
            };
            // The child applies its profile's settings, so it travels by name; a URL would leave it on the active profile.
            if (_config.Profiles.Resolution.ProfileName is { Length: > 0 } profile) {
                psi.Environment[ProfileOverrides.ProfileVar] = profile;
                psi.Environment.Remove(ProfileOverrides.UrlVar);
            } else {
                psi.Environment[ProfileOverrides.UrlVar] = _config.ServerUrl;
            }
            psi.ArgumentList.Add("generate-whats-done");
            psi.ArgumentList.Add(sessionId);

            using var proc = Process.Start(WindowsLaunchCommand.Apply(psi, _config.Binaries));

            if (proc is null) {
                LogWhatsDoneSpawnFailed(null, sessionId);

                return;
            }

            // Detach: close redirected streams so we don't hold pipes for the child's
            // lifetime. The child runs to completion on its own and posts its result
            // to the server.
            proc.StandardInput.Close();
            proc.StandardOutput.Close();
            proc.StandardError.Close();

            LogWhatsDoneSpawned(sessionId, proc.Id);
        } catch (Exception ex) {
            LogWhatsDoneSpawnFailed(ex, sessionId);
        }
    }

    /// <summary>True only for input that IS the command — exactly <c>/quit</c> or <c>/exit</c>
    /// after trimming — never for prose that merely mentions one.</summary>
    internal static bool IsQuitCommand(string text) {
        var trimmed = text.AsSpan().Trim();

        return trimmed.Equals("/quit", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("/exit", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The reasons this daemon drops a dispatched input, as the server records them. Stable
    /// tokens, not prose: the surface shows which one applied, and <c>unknown_agent</c> additionally
    /// stands as per-id absence proof from the only daemon that could have hosted the agent.</summary>
    internal static class SendInputDropReason {
        public const string UnknownAgent      = "unknown_agent";
        public const string PrivateAgent      = "private_agent";
        public const string ReaperClaimed     = "reaper_claimed";
        public const string ReaperClaimedLate = "reaper_claimed_late";
        public const string QueueFull         = "queue_full";
        public const string DeliveryFailed    = "delivery_failed";
        /// <summary>No text and no files: a terminal writes no row for it, or keeps it to prefix the next message.</summary>
        public const string TextEmpty         = "text_empty";
        /// <summary>The daemon has told the server it is shutting down, and takes no new input.</summary>
        public const string DaemonShuttingDown = "daemon_shutting_down";
        /// <summary>Written, but the agent started no turn from it: the input never reached the model.</summary>
        public const string TurnNotStarted    = "turn_not_started";
        /// <summary>A question, permission prompt or terminal dialog is open that a compaction could reach.</summary>
        public const string PromptOpen            = "prompt_open";
        /// <summary>An earlier compaction of the agent is still queued or running.</summary>
        public const string CompactionRunning     = "compaction_running";
        public const string CompactionUnsupported = "compaction_unsupported";
    }

    /// An attachment refusal's or a terminal-only command's wording is what the sender can act on. Every other drop
    /// stays the stable token: wake-ups classify on that set.
    static string ReportedDropReason(InputDeliveryOutcome outcome) =>
        outcome.Reason == SendInputDropReason.DeliveryFailed && outcome.Error is { } error && IsActionableDrop(error)
            ? error
            : outcome.Reason!;

    static bool IsActionableDrop(string error) =>
        error is AttachmentRefusals.ReviewParticipant
            or AttachmentRefusals.NeedsOwnedWorktree
            or AttachmentRefusals.QuitTakesNone
            or ITerminalOnlyCommands.Refusal
        || error.StartsWith("attachment ", StringComparison.Ordinal);

    /// <summary>Reports a drop to the server, when the dispatch carried an id to name. Never throws:
    /// the drop has already happened, and a report that fails must leave the daemon exactly where
    /// reporting nothing would. Callers inside a held section report after releasing it — the invoke
    /// has no timeout of its own.</summary>
    async Task ReportInputDroppedAsync(SendInputCommand cmd, string reason) {
        if (cmd.DispatchId is not { } dispatchId) return;

        _dispatchedInputs.MarkDropped(dispatchId, reason);

        try {
            await _server.SendInputRejectedAsync(dispatchId, cmd.AgentId, reason);
        } catch (Exception ex) {
            LogSendInputRejectReportFailed(ex, cmd.AgentId, reason);
        }
    }

    /// <summary>Tells the server the dispatch was typed, so it stops resending it. Not awaited by the
    /// caller's delivery path: the report is a server round trip, and a lost one only earns a resend that
    /// is answered here again.</summary>
    void AcknowledgeInput(SendInputCommand cmd) {
        if (cmd.DispatchId is not { } dispatchId) return;

        _dispatchedInputs.MarkTaken(dispatchId);
        _ = _server.SendInputAckedAsync(dispatchId, cmd.AgentId);
    }

    /// <summary>Input queued behind an active turn is acknowledged once taken, since the server never
    /// resends to another daemon process; a write the runtime later loses is still reported, after the ack.
    /// Not awaited by the delivery path.</summary>
    async Task ReportLostWriteAsync(SendInputCommand cmd, string vendor, Task written) {
        try {
            await written.ConfigureAwait(false);
        } catch (Exception ex) {
            LogSendInputDeliveryFailed(ex, cmd.AgentId, vendor, SendInputDropReason.DeliveryFailed);
            await ReportInputDroppedAsync(cmd, SendInputDropReason.DeliveryFailed);
        }
    }

    /// <summary>False when the dispatch was seen before, and has been answered again as it was the first time.</summary>
    async Task<bool> AdmitDispatchAsync(SendInputCommand cmd) {
        if (cmd.DispatchId is not { } dispatchId) return true;

        switch (_dispatchedInputs.Admit(dispatchId, out var dropReason)) {
            case DispatchState.InFlight:
                LogSendInputDuplicateInFlight(cmd.AgentId, dispatchId);
                return false;
            case DispatchState.Taken:
                LogSendInputDuplicateTaken(cmd.AgentId, dispatchId);
                _ = _server.SendInputAckedAsync(dispatchId, cmd.AgentId);

                // A drop recorded since the admit is reported again, in case its own report never arrived.
                // The server records a rejection whether or not an ack reached it first.
                if (_dispatchedInputs.Peek(dispatchId, out var lost) == DispatchState.Dropped)
                    await ReportInputDroppedAsync(cmd, lost!);
                return false;
            case DispatchState.Dropped:
                await ReportInputDroppedAsync(cmd, dropReason!);
                return false;
        }

        return true;
    }

    async Task HandleSendInput(SendInputCommand cmd) {
        if (!await AdmitDispatchAsync(cmd)) return;

        if (ShutdownAnnounced) {
            await ReportInputDroppedAsync(cmd, SendInputDropReason.DaemonShuttingDown);
            return;
        }

        // Held for the mod and returned at once: this runs on the daemon's one sequential server dispatch.
        if (_attachments?.TakeInput(cmd) == true) return;

        try {
            switch (TryHoldForResume(cmd)) {
                // Acknowledged only once delivered: a resume that fails drops the round, and the server must
                // still be resending it then. Its resends meanwhile find it in flight and are ignored.
                case true:
                    return;
                case false:
                    await ReportInputDroppedAsync(cmd, SendInputDropReason.QueueFull);
                    return;
            }

            await DeliverSendInputAsync(cmd);
        } catch {
            if (cmd.DispatchId is { } failed) _dispatchedInputs.Forget(failed);

            throw;
        }
    }

    async Task DeliverSendInputAsync(SendInputCommand cmd) {
        var (agentId, text, attachmentIds, dispatchId) = cmd;

        if (!_agents.TryGetValue(agentId, out var agent)) {
            LogSendInputUnknownAgent(agentId, _agents.Count);
            await ReportInputDroppedAsync(cmd, SendInputDropReason.UnknownAgent);

            return;
        }

        if (agent.IsPrivate) {
            LogSendInputPrivateAgent(agentId);
            await ReportInputDroppedAsync(cmd, SendInputDropReason.PrivateAgent);

            return; // server-origin input ignored for private agents
        }

        LogSendInputReceived(agentId, agent.Runtime.Vendor, text.Length, attachmentIds?.Length ?? 0);

        var outcome = await DeliverInputAsync(agent, text, attachmentIds, dispatchId);

        if (outcome.Kind is InputDeliveryKind.Delivered or InputDeliveryKind.QuitRequested) AcknowledgeInput(cmd);
        if (outcome.Written is { IsCompletedSuccessfully: false } written) _ = ReportLostWriteAsync(cmd, agent.Runtime.Vendor, written);

        switch (outcome.Kind) {
            case InputDeliveryKind.QuitRequested:
                LogSendInputQuitCommand(agentId, agent.Runtime.Vendor);
                // Translated onto the same serial lane a server-origin stop rides.
                await HandleUnsequencedStopAgent(agentId);

                break;

            // Reported here rather than from inside the delivery section: the report is an unbounded
            // server round trip, and awaiting one while the per-agent gate is held would hold every
            // later input for that agent behind a stalled connection — and stretch the section the
            // reaper's own claim races against.
            case InputDeliveryKind.Dropped:
                await ReportInputDroppedAsync(cmd, ReportedDropReason(outcome));

                break;
        }
    }

    /// <summary>Delivers one message to an agent's runtime and says what happened. It reports
    /// nothing and stops nothing: answering whoever typed the message belongs to the caller, so a
    /// caller with a different sender to answer can reuse this write path unchanged. Everything the
    /// write depends on — the borrowed-snapshot refresh, attachment downloads, and the reap-claim
    /// checks that decide whether a condemned agent may still be written to — happens inside the
    /// agent's own delivery section.</summary>
    /// <param name="fromOwner">The session's owner sent it from a local surface, which only the owner can reach</param>
    internal async Task<InputDeliveryOutcome> DeliverInputAsync(
            AgentInstance agent, string text, string[]? attachmentIds, Guid? dispatchId = null, bool fromOwner = false, bool onlyIfWaiting = false) {
        if (string.IsNullOrWhiteSpace(text) && attachmentIds is not { Length: > 0 }) return InputDeliveryOutcome.Drop(SendInputDropReason.TextEmpty);

        if (agent.TerminalOnlyCommands is { } terminalOnly && await terminalOnly.IsTerminalOnlyAsync(text, _shutdownCts.Token)) {
            LogSendInputTerminalOnlyCommand(agent.Id, agent.Runtime.Vendor);

            return InputDeliveryOutcome.Drop(SendInputDropReason.DeliveryFailed, ITerminalOnlyCommands.Refusal);
        }

        // Refused before the section, so nothing is downloaded for a message that was never going to
        // be delivered. The ids are re-validated here whichever lane they arrived on: the local frame
        // checks them too, but a server dispatch reaches this method directly. A borrowed cwd is the
        // user's own checkout — a vendor whose files would land there gets none — and a TUI-less
        // runtime's quit command never reaches a model, so files fetched for it would be orphaned.
        if (attachmentIds is { Length: > 0 }) {
            if (AttachmentIds.Validate(attachmentIds) is { } invalid) return RefuseAttachments(invalid);
            if (agent.Kind != LaunchKind.Default) return RefuseAttachments(AttachmentRefusals.ReviewParticipant);

            if (agent is { Placement: AttachmentPlacement.Worktree, Work: WorkLocation.BorrowedCwd or WorkLocation.InPlace })
                return RefuseAttachments(AttachmentRefusals.NeedsOwnedWorktree);

            if (!agent.Runtime.EmitsTerminalOutput && IsQuitCommand(text))
                return RefuseAttachments(AttachmentRefusals.QuitTakesNone);
        }

        // A quit command typed into chat: a runtime with no TUI has nothing that interprets it, so
        // forwarding would hand the text to the model as an ordinary prompt — at best role-played
        // ("Quitting"), never a stop. PTY runtimes keep receiving the text verbatim: their TUI owns
        // the command's meaning. The runtime is what journals a delivered prompt, so the one text it
        // never sees is recorded here: the chat renders the journal alone.
        if (!agent.Runtime.EmitsTerminalOutput && IsQuitCommand(text)) {
            agent.Journal?.Record(AcpEventTranslator.BuildUserMessage(seq: 0, _time.GetUtcNow().ToString("O"), text) with { DispatchId = dispatchId });

            return InputDeliveryOutcome.QuitRequested;
        }

        // Codex turn diagnostic: whether to run the post-send rollout probe, plus this round's
        // generation and the rollout length sampled just BEFORE delivery. The probe reads a rollout
        // Codex's own CLI writes; an envelope-sourced Codex has none, and its TranscriptPath names
        // the daemon's journal instead.
        var   isCodex       = agent.Runtime.EmitsTerminalOutput
                           && string.Equals(agent.Runtime.Vendor, "codex", StringComparison.OrdinalIgnoreCase);
        long? codexBaseline     = null;
        long  codexGen          = 0;
        ulong codexAttestations = 0;

        InputDeliveryOutcome outcome;

        await agent.BorrowedSnapshotGate.WaitAsync(_shutdownCts.Token);
        try {
            outcome = await DeliverInSectionAsync();
        } finally {
            agent.BorrowedSnapshotGate.Release();
        }

        // Armed outside the section, and only for a write that actually landed.
        if (isCodex && outcome.Kind is InputDeliveryKind.Delivered)
            ArmCodexTurnProbe(agent, codexBaseline, codexAttestations, codexGen, dispatchId);

        return outcome;

        // The outcome's reason stays the drop token. An attachment refusal's wording is what the
        // report carries, so the sender can read which refusal it was.
        InputDeliveryOutcome RefuseAttachments(string detail) {
            LogSendInputAttachmentsRefused(agent.Id, detail);

            return InputDeliveryOutcome.Drop(SendInputDropReason.DeliveryFailed, detail);
        }

        async Task<InputDeliveryOutcome> DeliverInSectionAsync() {
            const string TearingDown = "agent teardown has started";

            // Losing side of the reap claim: a reap-claimed agent gets nothing — no write, no clock
            // advance. Failing the dispatch here rather than writing into a dying runtime is
            // deliberate; the server heals it on resubmit.
            if (agent.IsReapClaimed) {
                LogSendInputReapClaimed(agent.Id);

                return InputDeliveryOutcome.Drop(SendInputDropReason.ReaperClaimed);
            }

            // Teardown latches CleanupStarted before its first destructive step and never waits for
            // this section, so a delivery admitted while the agent was live can otherwise download
            // into — and recreate — a root CleanupAgentAsync is removing.
            if (agent.IsCleanupStarted)
                return InputDeliveryOutcome.Drop(SendInputDropReason.DeliveryFailed, TearingDown);

            // Fails closed: a refresh that failed has already terminated the reviewer rather than
            // leave it on a possibly-partial snapshot, so this round is over.
            if (!await TryRefreshBorrowedSnapshotAsync(agent))
                return InputDeliveryOutcome.Drop(SendInputDropReason.DeliveryFailed, "borrowed snapshot refresh failed");

            AttachmentBatch? batch   = null;
            var              message = text;

            // Inside the section, so the fetcher's sweep of its own stale staging directories can
            // never run beside another fetch for this agent.
            if (attachmentIds is { Length: > 0 }) {
                var root = agent.Placement == AttachmentPlacement.DaemonStore
                    ? _attachmentStore.DirectoryFor(agent.Id)
                    : Path.Combine(agent.Worktree.Path, ".attached");
                var fetch = await _attachmentFetcher.FetchAsync(root, agent.Placement, attachmentIds, _shutdownCts.Token);

                // Fails the whole message rather than delivering a prompt that talks about files the
                // agent has not got.
                if (fetch.Batch is null) {
                    LogAttachmentFetchFailed(agent.Id, fetch.FailedId, fetch.Error);

                    return InputDeliveryOutcome.Drop(
                        SendInputDropReason.DeliveryFailed, $"attachment {fetch.FailedId} unavailable: {fetch.Error}");
                }

                batch   = fetch.Batch;
                var trailer = AttachmentTrailer.For(batch.Paths);
                message = string.IsNullOrWhiteSpace(text) ? trailer : $"{text}\n\n{trailer}";
            }

            // The files become the agent's only once the prompt naming them has landed: every refusal
            // and every fault from here on takes the batch back with it, so a delivery nobody accepted
            // leaves nothing in the worktree.
            try {
                if (SendInputBeforeWriteHookForTest is { } beforeWrite) await beforeWrite();

                // Re-read HERE, not only on entry: the borrowed-snapshot refresh budget
                // (BorrowedSnapshotRefreshTimeout) plus any downloads routinely exceed the reap claim's
                // own gate wait (ReapClaimGateWait), so an unfenced claim can land mid-section. The latch
                // is monotonic 0→1 via Volatile.Read, so this re-read can never false-positive.
                if (agent.IsReapClaimed) {
                    LogSendInputReapClaimedLate(agent.Id);
                    batch?.Rollback();

                    return InputDeliveryOutcome.Drop(SendInputDropReason.ReaperClaimedLate);
                }

                // Same re-read for teardown, which the reap latch does not cover: every path but the
                // reaper's tears an agent down without claiming it.
                if (agent.IsCleanupStarted) {
                    batch?.Rollback();

                    return InputDeliveryOutcome.Drop(SendInputDropReason.DeliveryFailed, TearingDown);
                }

                // Only here: a message mid-delivery leaves the agent waiting until its write lands.
                if (onlyIfWaiting && !agent.ActivityClock.AwaitingInput) {
                    batch?.Rollback();

                    return InputDeliveryOutcome.Drop(SendInputDropReason.DeliveryFailed, "agent is on a turn");
                }

                // Under the gate and before the write: the bump retires the previous round's probe before
                // this input can grow the rollout, and the rollout length and attestation count are
                // sampled before anything this input starts can move them. A null baseline is handled in
                // ArmCodexTurnProbe.
                if (isCodex) {
                    codexGen          = Interlocked.Increment(ref agent.CodexTurnProbeGen);
                    codexAttestations = agent.ActivityClock.TurnAttestations;
                    if (agent.TranscriptPath is { } rolloutPath) codexBaseline = TryFileLength(rolloutPath);
                }

                // Sampled before the write: a turn can end while the delivery is still in flight, and
                // that wait is newer than the one this input answers.
                var waitGeneration = agent.ActivityClock.WaitGeneration;
                var written        = Task.CompletedTask;

                try {
                    // PTY runtimes use bracketed paste; ACP runtimes send a structured prompt.
                    if (dispatchId is { } dispatch) {
                        written = await agent.Runtime.SendDispatchedInputAsync(message, dispatch);
                        if (agent.BorrowedSnapshotSource is not null) await written;
                    } else if (agent.BorrowedSnapshotSource is not null)
                        await agent.Runtime.SendUserInputAndWaitForWriteAsync(message);
                    else if (fromOwner)
                        await agent.Runtime.SendOwnerInputAsync(message);
                    else
                        await agent.Runtime.SendUserInputAsync(message);
                } catch (InputNotAdmittedException ex) {
                    LogSendInputDeliveryFailed(ex, agent.Id, agent.Runtime.Vendor, SendInputDropReason.QueueFull);
                    batch?.Rollback();

                    return InputDeliveryOutcome.Drop(SendInputDropReason.QueueFull, ex.Message);
                } catch (Exception ex) {
                    LogSendInputDeliveryFailed(ex, agent.Id, agent.Runtime.Vendor, SendInputDropReason.DeliveryFailed);
                    batch?.Rollback();

                    return InputDeliveryOutcome.Drop(SendInputDropReason.DeliveryFailed, ex.Message);
                }

                // The runtime took the input, so the files are the agent's: nothing after this point may
                // take them back, even when a write still queued behind a turn or a dialog later fails.
                batch = null;

                // Input delivery counts as activity (AgentActivityClock.Advance(), shared with PTY
                // output/ACP envelopes/turn transitions); a refused or failed write above skips it.
                agent.ActivityClock.Advance();
                agent.ActivityClock.ClearAwaitingInputSince(waitGeneration);
                RecordRoundInput(agent, message);

                // One report per successfully handled invocation (SendInputCommand carries no round
                // identity, so a duplicate is tolerated and content-honest); fire-and-forget, contained,
                // one-way. Captured strictly after Advance() above, so it can never carry a pre-delivery
                // seq — monotonicity comes from _statusReportOrderingGate's acquisition order, never from
                // the order these Task.Run calls happen to be scheduled in.
                //
                // MUST offload rather than await here (lock order): _statusReportOrderingGate must never
                // be acquired while this agent's BorrowedSnapshotGate is held (see the gate's own doc).
                // Task.Run, not a bare discard — WaitAsync can complete synchronously on an uncontended
                // gate, which would otherwise run BuildStatusReport() (disk I/O) inline on this receive
                // loop while still holding BorrowedSnapshotGate.
                _ = Task.Run(() => SendDaemonStatusReportOnceAsync());

                LogSendInputDelivered(agent.Id, agent.Runtime.Vendor, message.Length);

                return InputDeliveryOutcome.Delivered with { Written = written };
            } catch {
                batch?.Rollback();

                throw;
            }
        }
    }

    /// <summary>
    /// Schedules the off-handler probe that watches a PTY Codex agent's rollout for growth past
    /// <paramref name="baseline"/>, the length sampled just before this input was delivered: the only
    /// turn-start signal a PTY runtime gives the daemon (see <see cref="CodexTurnObserver"/>). For a
    /// review-flow reviewer the probe also resubmits and fails a round that never starts (see
    /// <see cref="CodexRoundConfirmation"/>); for anyone else it only logs.
    ///
    /// <para><paramref name="gen"/> was bumped under the send gate before delivery, and a probe acts only
    /// while it is still the agent's latest, so a later round's growth is never credited to this one. A
    /// null baseline is logged and skipped, never read as "no turn".</para>
    /// </summary>
    void ArmCodexTurnProbe(AgentInstance agent, long? baseline, ulong attestations, long gen, Guid? dispatchId) {
        Interlocked.Increment(ref _codexProbesArmed);
        if (agent.TranscriptPath is not { } rolloutPath || baseline is not { } b) {
            LogCodexTurnRolloutUnresolved(agent.Id);
            return;
        }

        _ = Task.Run(() => ObserveCodexTurnAsync(agent, rolloutPath, b, attestations, gen, dispatchId));
    }

    async Task ObserveCodexTurnAsync(
            AgentInstance agent, string rolloutPath, long baseline, ulong attestations, long gen, Guid? dispatchId) {
        try {
            // Linked here, on the pool, so a teardown that already disposed ReadCts faults this probe
            // rather than the send.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(agent.ReadCts.Token, _shutdownCts.Token);

            long CurrentLength() {
                try { return new FileInfo(rolloutPath).Length; } catch { return -1; } // <0 ⇒ momentarily unreadable
            }

            bool IsCurrent() => Volatile.Read(ref agent.CodexTurnProbeGen) == gen;

            var startTs = _time.GetTimestamp();

            if (agent.Kind == LaunchKind.ReviewFlow) {
                var result = await CodexRoundConfirmation.ConfirmAsync(
                    CurrentLength, baseline, () => agent.ActivityClock.TurnAttestations, attestations,
                    () => agent.Runtime.ResubmitAsync(IsCurrent),
                    CodexRoundConfirmation.Window, CodexTurnObserveInterval, _time, cts.Token, IsCurrent);

                // Re-checked after the verdict: the in-loop check runs before each stat, so a newer
                // round's growth can still land in between.
                if (!IsCurrent()) return;

                switch (result.Verdict) {
                    case CodexRoundConfirmation.Verdict.Started:
                        LogCodexTurnStarted(agent.Id, (long)_time.GetElapsedTime(startTs).TotalMilliseconds);
                        break;
                    case CodexRoundConfirmation.Verdict.StartedAfterResubmit:
                        LogCodexTurnStartedAfterResubmit(agent.Id, (long)_time.GetElapsedTime(startTs).TotalMilliseconds);
                        break;
                    case CodexRoundConfirmation.Verdict.NotStarted:
                        await FailUnstartedCodexRoundAsync(agent, dispatchId, result.ResubmitWritten);
                        break;
                    case CodexRoundConfirmation.Verdict.Unavailable:
                        LogCodexTurnRolloutUnavailable(agent.Id);
                        break;
                }

                return;
            }

            var outcome = await CodexTurnObserver.ObserveGrowthAsync(
                CurrentLength, baseline, CodexTurnObserveTimeout, CodexTurnObserveInterval, _time, cts.Token, IsCurrent);

            if (!IsCurrent()) return;

            switch (outcome) {
                case CodexTurnObserver.Outcome.TurnObserved:
                    LogCodexTurnStarted(agent.Id, (long)_time.GetElapsedTime(startTs).TotalMilliseconds);
                    break;
                case CodexTurnObserver.Outcome.NotObserved:
                    LogCodexTurnNotObserved(agent.Id, CodexTurnObserveTimeout.TotalSeconds);
                    break;
                case CodexTurnObserver.Outcome.Unavailable:
                    // A rollout that became unreadable is a measurement gap, not evidence of no turn.
                    LogCodexTurnRolloutUnavailable(agent.Id);
                    break;
            }
        } catch (Exception ex) {
            LogCodexTurnObserveFailed(ex, agent.Id);
        }
    }

    /// <summary>The stop detail a review-flow reviewer is ended with when its round never started a turn.</summary>
    internal const string CodexRoundNotStartedReason = "codex_reviewer_turn_not_started";

    /// <summary>
    /// Ends a review-flow reviewer whose round never started a turn, so the flow fails the round now, with
    /// this reason, rather than at its inactivity bound. The server settles a round on its participant's
    /// stop; a rejected dispatch only retires the message, so the report goes out ahead of the stop. It is
    /// not awaited before the terminate: while the reviewer lives, an Enter whose write is still pending
    /// can land and start a turn after this verdict. No graceful <c>/exit</c>: typed behind the unsent
    /// round, it would submit both.
    /// </summary>
    internal async Task FailUnstartedCodexRoundAsync(AgentInstance agent, Guid? dispatchId, bool resubmitWritten) {
        if (agent.IsCleanupStarted || agent.IsReapClaimed || agent.Runtime.HasExited) return;

        LogCodexRoundNotStarted(agent.Id, (CodexRoundConfirmation.Window * 2).TotalSeconds, resubmitWritten);

        // A resend is refused the same way, since the report below may never reach the server.
        if (dispatchId is { } dropped) _dispatchedInputs.MarkDropped(dropped, SendInputDropReason.TurnNotStarted);

        var report = dispatchId is { } dispatch && !agent.IsServerSilent
            ? ReportUnstartedRoundAsync(dispatch)
            : Task.CompletedTask;

        agent.StopDetail ??= CodexRoundNotStartedReason;
        agent.PendingEndReason = CodexRoundNotStartedReason;
        try { await agent.Runtime.TerminateAsync(TimeSpan.FromSeconds(10)); } catch (Exception ex) { LogStopError(ex, agent.Id); }

        await report;

        async Task ReportUnstartedRoundAsync(Guid rejected) {
            try {
                await _server.SendInputRejectedAsync(rejected, agent.Id, SendInputDropReason.TurnNotStarted);
            } catch (Exception ex) {
                LogSendInputRejectReportFailed(ex, agent.Id, SendInputDropReason.TurnNotStarted);
            }
        }
    }

    static long? TryFileLength(string path) {
        try { return new FileInfo(path).Length; } catch { return null; }
    }

    static readonly TimeSpan BorrowedSnapshotRefreshTimeout = TimeSpan.FromSeconds(30);

    async Task<bool> TryRefreshBorrowedSnapshotAsync(AgentInstance agent) {
        if (agent.BorrowedSnapshotSource is not { } source || agent.Work != WorkLocation.OwnedWorktree)
            return true;

        using var cap     = new CancellationTokenSource(BorrowedSnapshotRefreshTimeout, _time);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, cap.Token);
        try {
            await agent.Runtime.WaitForTurnIdleAsync(timeout.Token);
            var auth = await new BorrowAuthorizer(_config).AuthorizeBorrowAsync(source);
            if (!auth.Allowed ||
                !SameFileSystemPath(auth.CanonicalCwd, source) ||
                !SameFileSystemPath(auth.CanonicalGitRoot, agent.Worktree.SourceRepo))
                throw new InvalidOperationException($"borrow_auth_failed: {auth.Reason ?? "source_identity_changed"}");
            var generation = await _worktreeManager.SyncBorrowedSnapshotFromSourceAsync(
                agent.Worktree.SourceRepo, agent.Worktree.SnapshotRoot ?? agent.Worktree.Path,
                // The prefix computed at creation, carried — never re-derived. The only path available
                // here is the TARGET-side execution path, and deriving from that is what lets the launch
                // cwd and the exclusion classifier end up on two different spellings.
                agent.Worktree.GitRelativeCwd
                    ?? throw new InvalidOperationException(
                        "borrowed_snapshot_git_relative_cwd_missing"),
                [], agent.Worktree.ReviewContextRoot
                    ?? throw new InvalidOperationException(
                        "borrowed_snapshot_review_context_missing"), timeout.Token);
            var reviewerToken = agent.ReviewerBridgeToken
                ?? throw new InvalidOperationException(
                    "borrowed_snapshot_review_context_token_missing");
            var retired = _permissionBridge.PublishReviewerContext(reviewerToken, generation);
            if (retired is not null)
                WorktreeManager.RemoveReviewContextGeneration(retired);
            return true;
        } catch (Exception ex) when (ex is not OperationCanceledException || !_shutdownCts.IsCancellationRequested) {
            LogBorrowedSnapshotRefreshFailed(ex, agent.Id);
            // Fail closed: the disposable snapshot may be partial, so terminate this reviewer
            // and never retry or reuse it for another round.
            agent.PendingEndReason = "borrowed_snapshot_refresh_failed";
            try { await agent.Runtime.TerminateAsync(TimeSpan.FromSeconds(10)); } catch { /* cleanup owns final reap */ }
            return false;
        }
    }

    static bool SameFileSystemPath(string? left, string? right) =>
        left is not null && right is not null && string.Equals(
            Path.GetFullPath(left), Path.GetFullPath(right),
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);

    async Task HandleSendSpecialKey(string agentId, string key) {
        if (_attachments?.TakeKey(agentId, key) == true) return;

        if (!_agents.TryGetValue(agentId, out var agent)) {
            LogSendSpecialKeyUnknownAgent(agentId, key, _agents.Count);
            return;
        }

        if (agent.IsPrivate || !AcceptsTypedInput(agent.Kind)) return;

        if (IsClosingToInput(agent)) return;

        if (!IsSubmit(SpecialKeyMap.ToBytes(key))) agent.ActivityClock.NoteViewerInput();
        await agent.Runtime.SendSpecialKeyAsync(key);
    }

    /// <summary>Teardown keeps the agent in <c>_agents</c> while it disposes the runtime, so a
    /// keystroke arriving then would otherwise reach a PTY that is closing.</summary>
    static bool IsClosingToInput(AgentInstance agent) =>
        agent.IsCleanupStarted || agent.IsReapClaimed || agent.Runtime.HasExited;

    async Task HandleSendRawInput(SendRawInputCommand cmd) {
        if (!_agents.TryGetValue(cmd.AgentId, out var agent)) {
            LogSendRawInputUnknownAgent(cmd.AgentId, _agents.Count);
            return;
        }

        if (agent.IsPrivate || !AcceptsTypedInput(agent.Kind)) return;

        if (IsClosingToInput(agent)) return;

        byte[] bytes;

        try {
            bytes = Convert.FromBase64String(cmd.Data);
        } catch (FormatException) {
            LogSendRawInputUndecodable(cmd.AgentId, cmd.DispatchId);
            return;
        }

        if (bytes.Length == 0) return;

        var waitGeneration = agent.ActivityClock.WaitGeneration;
        var submit = IsSubmit(bytes);
        if (!submit) agent.ActivityClock.NoteViewerInput();

        try {
            await agent.Runtime.SendRawInputAsync(bytes);
            if (submit) agent.ActivityClock.ClearAwaitingInputSince(waitGeneration);
        } catch (NotSupportedException) {
            LogSendRawInputNotSupported(cmd.AgentId, agent.Runtime.Vendor);
        }
    }

    Task<string[]> HandleFindRepoForRemote(FindRepoForRemoteRequest req)
        => _repoMatcher.FindAsync(req.Owner, req.Repo, req.CandidatePaths ?? [], _shutdownCts.Token, req.ResolveWorktrees);

    /// <summary>
    /// Handles the server's <c>ProbeBorrowSource</c> client-result invocation:
    /// "can you borrow this path?". Delegates the actual policy (allowlist, git-root resolution,
    /// symlink canonicalization) to <see cref="BorrowAuthorizer"/> — constructed fresh over the
    /// daemon's current <see cref="DaemonConfig"/> so a config reload is picked up on the next probe —
    /// and maps its <see cref="BorrowAuthResult"/> onto the wire-facing <see cref="BorrowProbeResult"/>.
    /// </summary>
    async Task<BorrowProbeResult> HandleProbeBorrowSource(string path) {
        var result = await new BorrowAuthorizer(_config).AuthorizeBorrowAsync(path);

        return new BorrowProbeResult(result.Allowed, result.CanonicalCwd, result.CanonicalGitRoot, result.Reason);
    }

    /// <summary>
    /// Handles the server's <c>ResolveReviewerModel</c> client-result invocation — the
    /// side-effect-free reviewer-model preflight. PURE resolution: it consults the SELECTED vendor's
    /// advertised resolver first (via the shared cross-vendor coordinator, which inspects the OTHER
    /// advertised unattended resolvers only after the selected one rejects, to name a mismatch vendor)
    /// and NEVER spawns a subprocess, creates a worktree, or writes config. Echoes the exact
    /// <c>RequestId</c>/<c>Vendor</c>; returns the daemon's own RPC protocol version so a protocol drift
    /// fails the preflight closed; and maps the daemon-internal disposition set onto the server's
    /// accepted/unavailable/invalid wire dispositions (a vendor mismatch becomes an <c>unavailable</c>
    /// carrying <c>RecognizedVendor</c>).
    /// </summary>
    ReviewerModelResolveResponseV1 HandleResolveReviewerModel(ReviewerModelResolveRequestV1 req) {
        // The ADVERTISED unattended resolvers — the same predicate DaemonRunner.ComputeUnattendedVendor-
        // Capabilities gates the capability on (installed + unattended-certified + resolver present).
        // Vendor-neutral: we read each factory's own resolver, never a central vendor→model table.
        var advertised = _runtimeFactories.Values
            .Where(f => f.IsAvailable() && f is { SupportsUnattended: true, ReviewerModelResolver: not null })
            .Select(f => f.ReviewerModelResolver!)
            .ToList();

        // The coordinator resolves on the SELECTED vendor's resolver first and inspects the OTHER
        // advertised resolvers only after the selected one rejects (to name a mismatch vendor).
        var resolution = ReviewerModelResolvers.Resolve(req.Vendor, req.RequestedModel, advertised);

        // Echo the exact RequestId + Vendor (the server rejects a mismatch), and return THIS daemon's own
        // RPC protocol version — never an echo of the request's expectation — so a protocol drift on
        // either side is detected and fails the preflight CLOSED.
        var response = new ReviewerModelResolveResponseV1(
            req.RequestId, req.Vendor, ReviewerModelResolvers.RpcProtocolVersion, Disposition: "unavailable");

        return resolution.Disposition switch {
            ReviewerModelDisposition.Accept => response with {
                Disposition             = "accepted",
                CanonicalRequestedModel = resolution.CanonicalRequestedModel,
                LaunchModel             = resolution.LaunchModel,
                EquivalenceKey          = resolution.EquivalenceKey,
            },
            // A cross-vendor recognition maps to unavailable with the ordinal-first OTHER vendor named;
            // the server re-validates RecognizedVendor against what this daemon currently advertises.
            ReviewerModelDisposition.VendorMismatch => response with {
                Disposition      = "unavailable",
                RecognizedVendor = resolution.DiagnosticCode,
            },
            ReviewerModelDisposition.Invalid => response with {
                Disposition    = "invalid",
                DiagnosticCode = resolution.DiagnosticCode,
            },
            // Unavailable, or any unexpected disposition — fail closed as plain unavailable.
            _ => response,
        };
    }

    /// <summary>
    /// Builds the post-launch <see cref="ExplicitReviewerModelResolvedV1"/> report for an
    /// explicit-model reviewer launch, or <see langword="null"/> when it cannot be built (no resolver for
    /// the vendor, or the launch model no longer resolves — both fail the report closed rather than send
    /// an unvalidatable one). The reported <c>EquivalenceKey</c> is DERIVED from the concrete launch model
    /// via the SAME resolver (so the server's key-equality validation is meaningful, not a trivial echo),
    /// and the <c>PolicyVersion</c> is the resolver's own per-vendor policy version. Pure/static so it is
    /// unit-testable in isolation from the launch gauntlet.
    /// </summary>
    static ExplicitReviewerModelResolvedV1? BuildExplicitReviewerModelReport(
            string agentId, string vendor, ExplicitReviewerModelLaunch block, IReviewerModelResolver? resolver) {
        // The explicit path is gated by the server on the vendor advertising a resolver — defensively,
        // no resolver means we can neither derive nor validate a key: fail the report CLOSED.
        if (resolver is null) return null;

        // The concrete model the daemon launched with is the server-pinned LaunchModel VERBATIM. For
        // Codex this is load-bearing: its slug-level equivalence key is date-SENSITIVE, so reporting a
        // date-suffixed session-metadata model would drift the key and fail the server's echo
        // validation (see the Codex_DatedSlug regression test). For Claude the family-level key absorbs
        // any date, so the launch model's key still matches the pinned family anchor.
        var resolution = resolver.Resolve(block.LaunchModel);

        // Derive the equivalence key from that concrete model via the SAME resolver — so the server's
        // key-equality check is meaningful, not a trivial echo of the pinned block. A launch model that
        // no longer anchored-accepts (a policy drift) can't produce a valid report: fail closed.
        if (resolution.Disposition != ReviewerModelDisposition.Accept || resolution.EquivalenceKey is null)
            return null;

        return new ExplicitReviewerModelResolvedV1(
            AgentId:         agentId,
            LaunchAttemptId: block.LaunchAttemptId,
            Vendor:          vendor,
            ResolvedModel:   block.LaunchModel,          // verbatim — never recanonicalized/date-suffixed
            PolicyVersion:   resolver.PolicyVersion,     // the per-vendor resolver policy version
            EquivalenceKey:  resolution.EquivalenceKey); // DERIVED via the resolver; equals the pinned key
    }

    /// <summary>
    /// Registers an agent with the server exactly as a UI-launched agent: AgentRegistered +
    /// terminal dims + AgentRunStarted, then persists/announces the repo path. No-ops for a
    /// PrivateLocal agent. Shared by the hosted launch and the registered local launch so the
    /// two cannot drift. Dims come from <see cref="AgentInstance.CurrentCols"/>/<c>CurrentRows</c>
    /// (hosted = HostedPtyCols/Rows; local = the client's terminal size). A refusal sends nothing
    /// further: the server holds no entry for the dims or the run to attach to. After a refusal about
    /// the reporting connection, they follow the next registration the server takes.
    /// </summary>
    async Task<AgentRegisteredResponse> RegisterAgentAsync(AgentInstance agent) {
        if (agent.IsPrivate) return AgentRegisteredResponse.Accepted;

        var resumed      = agent.AnnouncedResumedSessionId;
        var registration = await _server.AgentRegisteredAsync(agent.Id, agent.Prompt, agent.Model, agent.Effort, agent.RepoPath, agent.SandboxPolicy, agent.ApprovalPolicy, agent.PermissionPreset, agent.RuntimeTransport, agent.Vendor, agent.StartTitle, agent.ContinuesAgentId,
            agent.Account?.Directory, agent.Account?.AccountId, CurrentAccountLabel(agent.Account?.AccountId, agent.Account?.Label),
            resumed, resumeFirstAnnounce: resumed is not null && !agent.ResumeAnswered, kcapSessionId: agent.KcapSessionId);

        // The agent stays reported, so the registration that follows the connection's recovery sends it again.
        if (registration.RefusesConnection) {
            LogRegistrationRefusedForConnection(agent.Id, registration.RefusedReason);
            agent.RunStartTask = OnceRegisteredAsync(agent, () => StartRegisteredRunAsync(agent));

            return registration;
        }

        // A server that cannot answer may be upgraded before the next registration, which must then still be the first.
        if (registration.Answered) agent.ResumeAnswered = true;

        if (!registration.Registered) {
            agent.RefuseRegistration(registration.RefusedReason);
            LogRegistrationRefused(agent.Id, registration.RefusedReason);
            return registration;
        }

        agent.AcceptRegistration();
        await StartRegisteredRunAsync(agent);

        return registration;
    }

    /// <summary>Why the server holds no entry for a resumed agent, or null when it holds one. After a refusal about
    /// the reporting connection, the registration that follows the connection's recovery answers for it, if it comes
    /// within <see cref="DaemonConfig.ResumeReadinessWindow"/>: the resume is judged once the launch returns, and must
    /// not be judged before the server holds the agent.</summary>
    async Task<string?> ResumeRefusalAsync(AgentInstance agent, AgentRegisteredResponse registration) {
        if (registration.Registered) return null;
        if (!registration.RefusesConnection) return registration.RefusedReason ?? "";

        try {
            if (await agent.Registration.WaitAsync(_config.ResumeReadinessWindow, _time, agent.ExitedCts.Token) && !agent.RegistrationRefused) return null;
        } catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) {
            // Unanswered, it is refused like any other: the resume goes on under a new id.
        }

        agent.RefuseRegistration(registration.RefusedReason);

        return agent.RegistrationRefusal;
    }

    /// <summary>Runs work that needs the server to hold the agent, once it does: at once after an accepted launch
    /// registration, and after the next registration when the launch's was refused for its connection.
    /// <paramref name="refused"/> runs instead once the server refuses the agent. Contains its own faults.</summary>
    async Task OnceRegisteredAsync(AgentInstance agent, Func<Task> registered, Func<Task>? refused = null) {
        // Cancelled by every teardown, so a wait for a server that never takes the agent ends with it.
        var lifetime = agent.ExitedCts.Token;

        try {
            // A refusal can follow the acceptance before this resumes.
            var accepted = await agent.Registration.WaitAsync(lifetime) && !agent.RegistrationRefused;

            await (accepted ? registered() : refused?.Invoke() ?? Task.CompletedTask);
        } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) {
            // The agent ended before the server held it.
        } catch (Exception ex) {
            LogRegisteredWorkFailed(ex, agent.Id);
        }
    }

    /// <summary>What a launch reports once the server holds the agent. Nothing for an agent refused or ended meanwhile:
    /// a run start after the stop would mark the run running again.</summary>
    async Task StartRegisteredRunAsync(AgentInstance agent) {
        if (agent.RegistrationRefused || agent.ExitedCts.IsCancellationRequested) return;

        // Report the PTY size so read-only viewers lock their xterm to it. Best-effort. The exit or the shutdown
        // cancels it, because finalization and the shutdown's lane drain both wait for this start.
        try {
            using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, agent.ExitedCts.Token);
            await _server.SendTerminalDimensionsAsync(agent.Id, agent.CurrentCols, agent.CurrentRows, sendCts.Token);
        } catch (OperationCanceledException) when (agent.ExitedCts.IsCancellationRequested) {
            return;
        } catch (Exception ex) {
            ReportDimsSendFailed(ex, agent.Id);
        }

        // Under the gate a stop's report is queued under, so a start never follows that report either.
        lock (agent.StatusSendGate) {
            bool stopping;
            lock (_ledgerLock) stopping = agent.StopRequested;
            if (stopping || agent.RegistrationRefused || agent.ExitedCts.IsCancellationRequested) return;

            _ = _server.AppendAgentRunEventAsync(
                agent.Id,
                new AgentRunStarted(agent.Prompt, agent.Model, agent.Effort, agent.RepoPath, agent.Worktree.Path, agent.Vendor)
            );
        }

        // Persist repo path and notify server so the launch dialog updates. A scratch workspace is
        // deleted at teardown, so recording it would advertise a repository that no longer exists.
        if (!agent.ScratchWorkspace) _ = Task.Run(async () => {
                try {
                    await new RepoPathStore(_configRoot, _time).AddAsync(agent.RepoPath);
                    await _server.UpdateRepoPathsAsync();
                } catch (Exception ex) {
                    LogRepoPathPersistFailed(ex, agent.Id);
                }
            }
        );
    }

    /// <summary>The only caller of <c>AgentStatusChangedAsync</c>. A failure status is always sent. Any
    /// other status for a runtime that can publish a termination verdict is initiated under that runtime's
    /// gate, so it cannot follow — and clear — a launch failure. Nothing is sent for an agent whose
    /// registration was refused.</summary>
    internal bool TrySendAgentStatus(AgentInstance agent, string status, string? sessionId, out Task send) {
        if (agent.RegistrationRefused) {
            send = Task.CompletedTask;
            return false;
        }

        Task Send() => _server.AgentStatusChangedAsync(agent.Id, status, sessionId ?? agent.SessionId);

        if (string.Equals(status, "Failed", StringComparison.Ordinal) || agent.Runtime is not ITerminationVerdictSource source) {
            send = Send();
            return true;
        }

        return source.TryInitiateNonFailureStatusSend(Send, out send);
    }

    /// <summary>
    /// Binds the ACP session to <paramref name="agent"/> (<c>AcpSessionStarted</c>), after
    /// <see cref="RegisterAgentAsync"/> and before any transcript event, then registers the binding for
    /// reconnect and starts the forwarder on <see cref="AgentInstance.AcpForwarder"/>.
    ///
    /// Failures are logged and swallowed: the agent is already registered and running, and escaping into
    /// <see cref="HandleLaunchAgent"/>'s catch would remove the worktree of a live agent.
    ///
    /// <paramref name="acpCts"/> gates the bind and the forwarder so finalize can cancel them. The bind can
    /// block through a reconnect outage, so a liveness check after it stops a late bind from registering a
    /// binding for a dead agent, which would be replayed on every reconnect.
    /// </summary>
    async Task StartAcpForwardingAsync(AgentInstance agent, IAcpTranscriptSource transcript, string vendor, CancellationTokenSource acpCts) {
        var reopened = transcript.Reopened;
        if (reopened) agent.MarkReopenedTranscriptPending();

        try {
            await _server.AcpSessionStartedAsync(
                agent.Id,
                vendor,
                transcript.AcpSessionId,
                transcript.Cwd,
                transcript.ResolvedModel,
                null, // metadata: no wire-contract fields required for the prototype
                acpCts.Token
            );

            var acceptedSeq = -1L;

            if (reopened) {
                var cursor = await _server.SendAcpEventsAsync(agent.Id, transcript.AcpSessionId, [], acpCts.Token);

                if (cursor.Rejected) {
                    agent.TranscriptBound = false;
                    agent.TryRefuseReopenedTranscript();
                    LogReopenedTranscriptRefused(agent.Id);

                    return;
                }

                acceptedSeq = cursor.AcceptedSeq;
            }

            StartForwarderAfterBind(agent, transcript, vendor, acpCts, acceptedSeq);

            if (!reopened) return;

            if (agent.AcpForwarder is { } forwarder
             && await forwarder.Forwarder.FirstEventAccepted.WaitAsync(acpCts.Token)
             && agent.TryAcceptReopenedTranscript()) {
                transcript.ReleaseFirstTurn();

                return;
            }

            agent.TranscriptBound = false;
            agent.TryRefuseReopenedTranscript();
            LogReopenedTranscriptRefused(agent.Id);
        } catch (Exception ex) {
            if (reopened) agent.TryRefuseReopenedTranscript();
            LogAcpBindFailed(ex, agent.Id);
            agent.TranscriptBound = false;
            transcript.ServerBindSettled(bound: false);
        }
    }

    /// <summary>
    /// The post-bind half of ACP forwarding (everything AFTER the canonical session is bound): the
    /// liveness / TOCTOU guards, the local reconnect-binding registration, and the transcript
    /// forwarder build + run. Factored out of <see cref="StartAcpForwardingAsync"/> so the
    /// deferred-first-turn source-claim path — which binds via <c>AcpSessionSourceClaim</c>, NOT
    /// <c>AcpSessionStarted</c> — can reuse it verbatim without re-binding. Synchronous (no awaits). The
    /// CALLER owns the try/catch.
    ///
    /// <para><paramref name="acceptedSeq"/>: <c>-1</c> for a session the server holds no events of, which
    /// starts with SessionStarted@0; otherwise the server's cursor — a parked reviewer's source claim, or
    /// a session a restart resume reopened — and the forwarder sends no SessionStarted and numbers from
    /// the next seq.</para>
    /// </summary>
    void StartForwarderAfterBind(AgentInstance agent, IAcpTranscriptSource transcript, string vendor, CancellationTokenSource acpCts, long acceptedSeq = -1) {
        // Liveness check: the bind await (either path) can span a reconnect outage. If finalize already
        // ran (cancelling acpCts and/or removing the agent from _agents) while we waited, abort — do not
        // register a binding, build a forwarder, or start it for an agent that's finalizing or gone.
        if (acpCts.IsCancellationRequested || !_agents.ContainsKey(agent.Id)) {
            LogAcpBindAbortedAgentGone(agent.Id);

            return;
        }

        _server.RegisterAcpBinding(
            agent.Id,
            new AcpBindInfo(vendor, transcript.AcpSessionId, transcript.Cwd, transcript.ResolvedModel)
        );

        // Post-register re-check (TOCTOU): finalize can run between the liveness check above and this
        // register, having already cancelled/unregistered+cleaned up the agent — leaving the binding we
        // just registered stale (replayed on reconnect for a dead agent). Undo it. The finalizer's own
        // unconditional UnregisterAcpBinding covers the mirror case (finalize after this point);
        // UnregisterAcpBinding is idempotent so a double-remove is harmless.
        if (acpCts.IsCancellationRequested || !_agents.ContainsKey(agent.Id)) {
            _server.UnregisterAcpBinding(agent.Id);
            LogAcpBindAbortedAgentGone(agent.Id);

            return;
        }

        // A fresh bind (acceptedSeq < 0) synthesizes SessionStarted@0 and starts the local seq at
        // 0; an envelope-sourced rebind (acceptedSeq >= 0) suppresses SessionStarted and resumes numbering
        // from the canonical cursor, so round-2 events aren't deduped away against round-1's high-water.
        var isRebind = acceptedSeq >= 0;

        var sessionStarted = isRebind ? (AcpEventEnvelope?) null : AcpEventTranslator.BuildSessionStarted(
            seq: 0,
            _time.GetUtcNow().ToString("O"),
            cwd: transcript.Cwd,
            model: transcript.ResolvedModel,
            rawSessionId: transcript.AcpSessionId,
            repository: HostedSessionRepository.Read(transcript.Cwd, dir => LocalRepositorySupport.IdentityFor(_config.ConfigRoot, _config.ServerUrl, dir))
        );

        var forwarder = new AcpTranscriptForwarder(
            send: (batch, ct) => _server.SendAcpEventsAsync(agent.Id, transcript.AcpSessionId, batch, ct),
            initialEnvelope: sessionStarted,
            envelopes: transcript.Envelopes,
            logger: _logger,
            time: _time,
            resumeFromSeq: isRebind ? acceptedSeq : null,
            rejectionRetryBound: AcpRejectionRetryBound
        );

        var runTask = ForwardAcpTranscriptAsync(agent, forwarder, acpCts.Token);
        agent.AcpForwarder = new AcpForwarderHandle(forwarder, runTask);

        agent.TranscriptBound = true;
        transcript.ServerBindSettled(bound: true);
    }

    /// <summary>Binds a hook-recorded session so its interactions are admitted, and registers the binding so a
    /// reconnect binds it again. Failures are logged and swallowed, as for a transcript bind: the agent runs on,
    /// and its interactions are declined.</summary>
    async Task BindInteractionSessionAsync(AgentInstance agent, IAcpInteractionSource interactions, string vendor, CancellationTokenSource acpCts) {
        var bound = false;

        try {
            await _server.AcpSessionStartedAsync(agent.Id, vendor, interactions.AcpSessionId, agent.Worktree.Path, interactions.ResolvedModel, null, acpCts.Token);

            if (acpCts.IsCancellationRequested || !_agents.ContainsKey(agent.Id)) {
                LogAcpBindAbortedAgentGone(agent.Id);
                return;
            }

            _server.RegisterAcpBinding(agent.Id, new AcpBindInfo(vendor, interactions.AcpSessionId, agent.Worktree.Path, interactions.ResolvedModel));

            // Finalize may have unregistered between the check above and the register.
            if (acpCts.IsCancellationRequested || !_agents.ContainsKey(agent.Id)) {
                _server.UnregisterAcpBinding(agent.Id);
                LogAcpBindAbortedAgentGone(agent.Id);
                return;
            }

            bound = true;
        } catch (Exception ex) {
            LogAcpBindFailed(ex, agent.Id);
        } finally {
            interactions.ServerBindSettled(bound);
        }
    }

    static void SettleUnboundTranscript(AgentInstance agent, IAcpTranscriptSource transcript) {
        agent.TranscriptBound = false;
        transcript.ServerBindSettled(bound: false);
    }

    /// <summary>The held first turn of an agent the server refused: no claim can be made for it, and holding the
    /// turn would leave the agent idle for good.</summary>
    async Task BeginRefusedFirstTurnAsync(AgentInstance agent, IHostedAgentRuntime runtime) {
        try {
            await runtime.BeginFirstTurnAsync(agent.ReadCts.Token);
        } catch (Exception ex) {
            LogCleanupStepFailed(ex, "starting the first turn of an agent whose registration was refused", agent.Id);
        }
    }

    /// <summary>
    /// The deferred-first-turn SOURCE-CLAIM sequence, fired fire-and-forget after
    /// <c>RegisterAgentAsync</c> for a runtime that holds its first turn
    /// (<see cref="IHostedAgentRuntime.RequiresSourceClaimBeforeFirstTurn"/>). Ordering:
    /// <list type="number">
    /// <item>durably source-claim the session (server binds + writes the ownership ledger row);</item>
    /// <item>start the transcript forwarder WITHOUT re-binding (the claim already bound);</item>
    /// <item>dispatch the held first turn — the earliest instant any hook can fire, strictly after the
    ///       durable claim committed;</item>
    /// <item>clear the ledger's provisional flag in a background confirm loop.</item>
    /// </list>
    /// A <c>Rejected</c> claim (or a pre-source-claim server's method-not-found) is a coded launch
    /// failure that tears the agent down; a confirm failure NEVER does (the row stays provisional, and
    /// the server's live-owner expiry deferral + recovery settle it). Contains all its own faults — it
    /// is fire-and-forget with no outer catch. Every step is gated on <paramref name="acpCts"/>, so a
    /// finalize during any await aborts cleanly.
    /// </summary>
    async Task StartEnvelopeSourcedSessionAsync(
            AgentInstance agent, IHostedAgentRuntime runtime, IAcpTranscriptSource transcript,
            string vendor, CancellationTokenSource acpCts) {
        AcpSourceClaimOutcome claim;
        try {
            claim = await _server.AcpSessionSourceClaimAsync(agent.Id, transcript.AcpSessionId, acpCts.Token);
        } catch (OperationCanceledException) when (acpCts.IsCancellationRequested) {
            // The agent finalized while the claim was in flight — nothing bound, nothing to undo.
            LogAcpBindAbortedAgentGone(agent.Id);

            return;
        } catch (Exception ex) {
            // A pre-source-claim server (method-not-found) or any claim fault is unrecoverable — the
            // session can never be envelope-stamped. Tear down (coded launch failure).
            LogAcpSourceClaimFailed(ex, agent.Id);
            await FailEnvelopeSourcedLaunchAsync(agent.Id, AcpHostedAgentRuntimeFactory.DescribeLaunchFailure(ex));

            return;
        }

        if (claim.Outcome == AcpBindOutcome.Rejected) {
            // The server declined ownership (a stale/foreign/terminal binding). Unrecoverable for this
            // launch — the daemon must not proceed to a first turn on an unstamped session.
            LogAcpSourceClaimRejected(agent.Id);
            await FailEnvelopeSourcedLaunchAsync(agent.Id, "Hosted session source claim rejected by the server");

            return;
        }

        try {
            // The claim already bound server-side, so build the forwarder WITHOUT AcpSessionStarted. It
            // is running BEFORE the first turn dispatches, so it captures that turn's envelopes. Pass the
            // claim's canonical AcceptedSeq — -1 for a brand-new session (fresh SessionStarted@0),
            // or the resume high-water for a parked-reviewer rebind (suppress SessionStarted, resume seq).
            StartForwarderAfterBind(agent, transcript, vendor, acpCts, acceptedSeq: claim.AcceptedSeq);

            // StartForwarderAfterBind aborts silently if finalize ran (cancelled acpCts and/or removed the
            // agent) during the bind — re-check the SAME liveness before releasing the held first turn, so a
            // launch that finalized while binding never dispatches turn/start into a teardown. (The runtime
            // also observes acpCts inside BeginFirstTurnAsync; this closes the agent-removed-but-token-live
            // arm StartForwarderAfterBind guards on.)
            if (acpCts.IsCancellationRequested || !_agents.ContainsKey(agent.Id)) {
                LogAcpBindAbortedAgentGone(agent.Id);

                return;
            }

            // Dispatch the held first turn and await its response — the signal we confirm on.
            await runtime.BeginFirstTurnAsync(acpCts.Token);

            // Clear the ledger's provisional flag in the background: retries transient failures for as
            // long as the agent lives and NEVER tears it down. Reached only on a SUCCESSFUL first turn;
            // a first-turn failure throws into the catch below (which tears the agent down) and never
            // fires this.
            _ = ConfirmSessionLaunchLoopAsync(agent, transcript.AcpSessionId, claim.OwnershipToken, acpCts.Token);
        } catch (OperationCanceledException) when (acpCts.IsCancellationRequested) {
            LogAcpBindAbortedAgentGone(agent.Id);
        } catch (Exception ex) {
            // Forwarder-setup or first-turn DISPATCH failure — the launch cannot run, so tear it down,
            // symmetric with a claim failure (the alternative would leave a zombie holding a slot). This
            // fires ONLY for a real error; a finalize during BeginFirstTurnAsync is the OCE arm above. The
            // confirm never fired, so the still-provisional ledger row is closed by the server's Rule-2
            // expiry. FailEnvelopeSourcedLaunchAsync is no-throw, so awaiting it here is safe.
            LogAcpBindFailed(ex, agent.Id);
            await FailEnvelopeSourcedLaunchAsync(agent.Id, AcpHostedAgentRuntimeFactory.DescribeLaunchFailure(ex));
        }
    }

    /// <summary>Tears down a registered agent whose source claim failed — the proven
    /// <see cref="CleanupAgentAsync"/> (single-flight, disposes the runtime + releases the slot +
    /// unregisters) then <c>LaunchFailedAsync</c> composition, mirroring the launch outer-catch. Never
    /// <c>FinalizeAgentRunAsync</c>, which would classify a still-live process by exit code.
    /// <para>Guaranteed NO-THROW: it is awaited from the fire-and-forget source-claim task OUTSIDE any
    /// try, so a teardown fault (a cleanup or a LaunchFailed hub error) is contained here and logged
    /// rather than escaping as an unobserved task exception.</para></summary>
    async Task FailEnvelopeSourcedLaunchAsync(string agentId, string reason) {
        if (!_agents.TryGetValue(agentId, out var agent))
            return; // already finalizing/gone — its own teardown owns it

        // Mark the agent terminally Failed BEFORE CleanupAgentAsync disposes the runtime: disposal ends
        // the read loop, whose FinalizeAgentRunAsync classifies by exit code and would otherwise emit a
        // Completed/Failed AgentStatusChanged that races and could MASK this coded launch failure (a
        // later "Completed" clearing the server-side FailureReason). A pre-set "Failed" makes that
        // exit-code classification a no-op — the same guard the launch-verdict path uses (see the
        // "Force terminal Failed BEFORE the report" block in FinalizeAgentRunAsync).
        SetAgentStatus(agent, "Failed");

        try {
            await CleanupAgentAsync(agentId);
            await _server.LaunchFailedAsync(agentId, reason);
        } catch (Exception ex) {
            LogAcpBindFailed(ex, agentId); // contain the teardown fault (fire-and-forget caller has no catch)
        }
    }

    /// <summary>
    /// The background confirm loop: calls <c>ConfirmSessionLaunch</c> until it settles, retrying only
    /// transient (non-terminal) failures on a paced cadence for as long as the agent lives (gated on
    /// <paramref name="ct"/> == the agent's AcpCts). <c>Confirmed</c>/<c>AlreadyConfirmed</c> is done;
    /// <c>Superseded</c>/<c>NotFound</c> is permanent (stop); a thrown error is transient (retry after a
    /// delay). It NEVER tears the agent down — an unconfirmed row is benign (the server's live-owner
    /// expiry deferral protects it and its recovery settles it when connectivity returns).
    /// </summary>
    async Task ConfirmSessionLaunchLoopAsync(AgentInstance agent, string acpSessionId, long ownershipToken, CancellationToken ct) {
        while (!ct.IsCancellationRequested) {
            try {
                var outcome = await _server.ConfirmSessionLaunchAsync(acpSessionId, ownershipToken, ct);
                if (outcome is AcpLaunchConfirmOutcome.Superseded or AcpLaunchConfirmOutcome.NotFound)
                    LogConfirmSessionLaunchStopped(agent.Id, outcome.ToString());

                return; // Confirmed / AlreadyConfirmed / Superseded / NotFound are all terminal for this loop
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                return; // the agent finalized — stop quietly, never tear down
            } catch (Exception ex) {
                LogConfirmSessionLaunchRetrying(ex, agent.Id);
                try { await Task.Delay(ConfirmRetryDelay, _time, ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>
    /// Fire-and-forget wrapper around <see cref="AcpTranscriptForwarder.RunAsync"/> — a forwarder fault must NEVER
    /// crash the agent or the daemon. <see cref="AcpTranscriptForwarder.RunAsync"/> already swallows
    /// its own cancellation and retries indefinitely on a send failure, but this wrapper is the outer
    /// safety net for anything else that could still escape it (e.g. the transcript channel itself
    /// faulting from a translator bug upstream) — logged, never rethrown, so the returned task always
    /// completes successfully and <see cref="FinalizeAgentRunAsync"/> can safely await it.
    /// </summary>
    async Task ForwardAcpTranscriptAsync(AgentInstance agent, AcpTranscriptForwarder forwarder, CancellationToken ct) {
        try {
            await forwarder.RunAsync(ct);
        } catch (Exception ex) {
            LogAcpForwarderFaulted(ex, agent.Id);
        }

        // A group participant left running unrecorded would hold the group's turns open until the server's inactivity
        // bound; failing it lets the server see it stopped. Any other agent keeps running unrecorded, the forwarder's
        // warning its only trace. A reopened transcript still awaiting acceptance is its resume's to refuse. Run apart,
        // since the teardown waits for this forwarder's own task.
        if (forwarder.RefusedByServer && !ct.IsCancellationRequested && !agent.TryRefuseReopenedTranscript() && agent.InGroup
         && !Ending(agent)) {
            LogAcpTranscriptRejected(agent.Id);
            _ = Task.Run(() => Ending(agent) ? Task.CompletedTask : FailEnvelopeSourcedLaunchAsync(agent.Id, TranscriptRejectedReason),
                CancellationToken.None);
        }
    }

    /// <summary>An agent a stop, a keep or its own exit is already ending: a launch failure beside that would replace a keep
    /// or a clean stop with a failure on the server.</summary>
    bool Ending(AgentInstance agent) {
        lock (_ledgerLock)
            return agent.StopRequested || agent.IsCleanupStarted || agent.Runtime.HasExited || agent.PendingEndReason == StoppedKeepingSessionReason;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failing agent {AgentId}: the server kept rejecting its transcript")]
    partial void LogAcpTranscriptRejected(string agentId);

    /// <summary>
    /// Time budget for the ACP bounded final-drain — how long
    /// <see cref="FinalDrainAcpTranscriptAsync"/> waits for the forwarder's run task to finish
    /// draining (after the runtime is disposed) before giving up and letting
    /// <see cref="FinalizeAgentRunAsync"/> proceed to <see cref="ServerConnection.EndAgentSessionAsync"/>
    /// regardless. Deliberately small and independent of <see cref="EndAgentSessionBudget"/> — a
    /// slow/stuck drain degrades to "no trailing transcript", never a stacked delay on top of the
    /// session-end budget, and never pins shutdown (the primary invariant this exists to protect).
    /// Settable so tests don't wait for the real value.
    /// </summary>
    internal TimeSpan AcpFinalDrainBudget { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a transcript forwarder resends batches the server rejects before it gives up. Settable so tests
    /// don't wait the real value.</summary>
    internal TimeSpan AcpRejectionRetryBound { get; set; } = AcpTranscriptForwarder.DefaultRejectionRetryBound;

    /// <summary>The failure reported for an agent whose transcript the server still refused after that bound.</summary>
    internal const string TranscriptRejectedReason = "The server refused this agent's transcript, so nothing it did could be recorded.";

    /// <summary>Paced retry cadence for the background <c>ConfirmSessionLaunch</c> loop
    /// (transient failures only; it runs for the agent's lifetime and never tears it down). Settable so
    /// tests don't wait the real value.</summary>
    internal TimeSpan ConfirmRetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Disposes the ACP runtime FIRST so its <c>DisposeAsync</c> completes the
    /// transcript channel (courtesy-flushing any still-open aggregation run) — <paramref name="acpForwarder"/>'s
    /// run task can only ever return once that channel completes — then gives the forwarder a FINITE
    /// budget (<see cref="AcpFinalDrainBudget"/>) to drain whatever's left to the server before
    /// returning UNCONDITIONALLY. Never throws and never blocks past the budget: a disposal fault or
    /// a drain that exceeds it is logged, not propagated, so <see cref="FinalizeAgentRunAsync"/>'s
    /// own outage-cleanup guarantee (<see cref="EndAgentSessionBudget"/>) is never compounded by this
    /// call. This is also what keeps the forwarder stopped BEFORE the binding goes terminal (the
    /// caller ends the session immediately after this returns) — the ordering the hot-loop
    /// guard's edge case relies on in the normal (non-outage) flow.
    ///
    /// When the drain misses its budget, the forwarder is
    /// presumably still blocked/retrying a send against an unresponsive connection —
    /// <see cref="AcpTranscriptForwarder.RunAsync"/> otherwise retries indefinitely. Cancel
    /// <paramref name="agent"/>'s per-agent <see cref="AgentInstance.AcpCts"/> so it unwinds
    /// promptly (it is <c>ct</c>-aware at every await point) instead of leaking an orphaned task
    /// that keeps sending against an agent that's finalizing right now.
    /// </summary>
    async Task FinalDrainAcpTranscriptAsync(AgentInstance agent, AcpForwarderHandle acpForwarder) {
        try {
            await agent.Runtime.DisposeAsync();
        } catch (Exception ex) {
            LogCleanupStepFailed(ex, "disposing ACP runtime for final transcript drain", agent.Id);
        }

        var drained = await acpForwarder.RunTask.FinishedWithinAsync(AcpFinalDrainBudget, _time);

        if (!drained) {
            LogAcpFinalDrainTimedOut(agent.Id, AcpFinalDrainBudget.TotalSeconds);

            if (agent.AcpCts is { } acpCts) {
                try { await acpCts.CancelAsync(); } catch { /* best-effort — never let this pin teardown */ }
            }
        }
    }

    Task HandleResizeTerminal(ResizeTerminalCommand cmd) {
        // Ignore server-origin resize for private agents (defence-in-depth; see HandleStopAgent).
        if (_agents.TryGetValue(cmd.AgentId, out var agent) && !agent.IsPrivate) {
            // The server sends the min aggregate across all web viewers, or (0,0) when the
            // last web viewer left. Fold it into the same min-clamp as the local clients rather than
            // resizing the PTY directly — a small web viewer must not corrupt a large local terminal
            // (or vice-versa), and a departing web viewer must let the PTY grow back to the local size.
            //
            // (0,0) clears WebDims. Accept other dims only when they're positive AND fit the PTY's
            // ushort winsize — ignore anything else (negative, or > ushort.MaxValue) so a bad value
            // can't wrap on the cast and poison the shared clamp (e.g. a wrapped 0 would block all
            // resizing). The server already bounds-checks; this is defence-in-depth — the daemon must
            // not trust the wire.
            var clear = cmd is { Cols: 0, Rows: 0 };
            var valid = cmd is { Cols: > 0 and <= ushort.MaxValue, Rows: > 0 and <= ushort.MaxValue };

            if (clear || valid) {
                bool queued;

                lock (agent.SinksLock) {
                    agent.WebDims = clear ? null : new AgentInstance.Dim((ushort)cmd.Cols, (ushort)cmd.Rows);
                    ClampPtyLocked(agent);
                    queued = QueueSizeLocked(agent);
                }

                // Announce the clamped size so every web viewer re-locks.
                if (!queued) _ = SafeSendDimsAsync(agent);
            }
        }

        return Task.CompletedTask;
    }

    static readonly TimeSpan ReRegisterRetryDelay = TimeSpan.FromMilliseconds(250);
    const           int      ReRegisterMaxAttempts = 3;

    /// <summary>
    /// Re-registers this daemon's live agents with the server (AgentRegistered +
    /// AgentStatusChanged) so per-session ownership is restored after a (re-)connect. Wired into
    /// <see cref="ServerConnection.ReRegisterAgentsHook"/> and awaited inside
    /// <see cref="ServerConnection.RegisterDaemonAsync"/> BEFORE readiness is restored — so a
    /// permission invoke gated on <c>IsReady</c> can't fire before ownership recovery.
    ///
    /// Each agent's re-registration is retried a bounded number of times before giving up, so a
    /// transient blip doesn't leave that agent's ownership unrestored while the daemon still
    /// flips ready (the qodo "ready despite reregister failures" gap). On final failure we log and
    /// move on rather than throw: one agent's persistent failure must NOT withhold readiness for
    /// the whole daemon (that would block every other agent's permissions and loop reconnects).
    /// The bounded ownership-retry in <see cref="ServerConnection.RequestPermissionAsync"/> is the
    /// final safety net for the residual case.
    /// </summary>
    internal async Task ReRegisterAgentsAsync() {
        // PrivateLocal agents are never registered with the server, so never re-register them.
        foreach (var agent in _agents.Values.Where(a => (a.Status is "Starting" or "Running") && !a.IsServerSilent)) {
            // A published launch-window verdict (or its reported flag) means this agent is terminally
            // Failed and about to be unregistered by the finalizer — re-sending its (possibly stale
            // "Running") non-failure Status would clear the FailureReason the verdict's LaunchFailed
            // set server-side. The outer Status filter can still admit it during the race where the
            // finalizer has flipped the flag but not yet the Status field, so this inner re-check —
            // on the properly-ordered flag/verdict, not the plain Status — is what closes it. Skip
            // re-registration entirely; the finalizer owns this agent's terminal transition.
            if (VerdictForbidsNonFailureStatus(agent)) continue;

            for (var attempt = 1; ; attempt++) {
                try {
                    var registration = await _server.AgentRegisteredAsync(agent.Id, agent.Prompt, agent.Model, agent.Effort, agent.RepoPath, agent.SandboxPolicy, agent.ApprovalPolicy, agent.PermissionPreset, agent.RuntimeTransport, agent.Vendor, agent.StartTitle, agent.ContinuesAgentId,
                        agent.Account?.Directory, agent.Account?.AccountId, CurrentAccountLabel(agent.Account?.AccountId, agent.Account?.Label),
                        agent.AnnouncedResumedSessionId, resumeFirstAnnounce: agent.AnnouncedResumedSessionId is not null && !agent.ResumeAnswered,
                        kcapSessionId: agent.KcapSessionId);

                    // Silencing the agent here would leave it out of the next DaemonConnect, and the server would
                    // fail it as gone while it runs. The registration that follows the slot's recovery sends it again.
                    if (registration.RefusesConnection) {
                        LogReRegistrationRefusedForConnection(agent.Id, registration.RefusedReason);

                        break;
                    }

                    if (registration.Answered) agent.ResumeAnswered = true;

                    // A refusal about the agent is the server's answer, not a transient failure: it is not retried,
                    // and the agent is left out of later re-registrations too. A status sent for the refused id
                    // could clear the failure the server recorded for it.
                    if (!registration.Registered) {
                        agent.RefuseRegistration(registration.RefusedReason);
                        LogRegistrationRefused(agent.Id, registration.RefusedReason);

                        // The forwarder would go on sending the transcript under the refused id.
                        if (agent.AcpCts is { } acpCts) {
                            try { await acpCts.CancelAsync(); } catch { /* best-effort */ }
                        }

                        // Nothing will accept a refused agent's events, and it keeps running.
                        if (agent.Runtime is IAcpTranscriptSource { Reopened: true } held && !agent.Runtime.RequiresSourceClaimBeforeFirstTurn)
                            held.ReleaseFirstTurn();

                        // Readiness returns once this pass ends, and a live sink would then mirror under the refused id.
                        if (agent.CloudSink is { } cloud) {
                            try {
                                await cloud.StopAsync(TimeSpan.Zero);
                            } catch (Exception ex) {
                                LogCloudSinkStopFailed(ex, agent.Id);
                            }
                        }

                        break;
                    }

                    agent.AcceptRegistration();

                    // The acknowledgement is what re-registered means: whatever was written to
                    // the old connection may not have arrived, and that holds even if the sends
                    // below then fail. The pump holds the replay until readiness returns.
                    agent.CloudSink?.RequestResync();

                    // Re-gate the status send atomically under the runtime's own gate, per attempt:
                    // the outer pre-check cannot cover a verdict published DURING the AgentRegistered
                    // await above (or on a later retry). The gate suppresses the send if a verdict is
                    // now published, else initiates it before publication can proceed so it is
                    // ordered-before any LaunchFailed. Awaited OUTSIDE the lock (the gate only holds
                    // it across initiation), preserving the retry-on-failure semantics.
                    // A stop under way reports the ending once termination is confirmed; its Completed is not yet
                    // true. Started under the gate a stop's report takes, so it can never follow that report.
                    Task? statusSend;
                    lock (agent.StatusSendGate) {
                        // The stop state and the status together, under the lock a stop marks itself requested by.
                        string? status;
                        lock (_ledgerLock) status = agent.StopRequested ? null : agent.Status;
                        if (status is null) break;
                        if (!TrySendAgentStatus(agent, status, null, out statusSend))
                            break; // verdict published → terminal Failed; skip this agent's re-registration
                    }
                    await statusSend;

                    // Re-send the fixed PTY dims. The server stores them in memory, so a
                    // server restart (not just a daemon blip) wipes them — without this
                    // resend the read-only viewers never re-lock and the TUI garbles
                    // again exactly as before the fix. Best-effort: its own
                    // catch keeps a dims-send failure from escaping to the retry handler
                    // (which would re-register the agent) or withholding readiness.
                    try {
                        await _server.SendTerminalDimensionsAsync(agent.Id, agent.CurrentCols, agent.CurrentRows);
                    } catch (Exception ex) {
                        ReportDimsSendFailed(ex, agent.Id);
                    }

                    // The command list is server-side in-memory only, and the AgentRegistered above
                    // replaces a same-slot entry with a null-Commands record (and a server restart
                    // wiped it), so resend the cached list — otherwise the picker vanishes on every
                    // reconnect until a later update the one-shot Claude probe / handshake-only lists
                    // never send. Best-effort, like the dims resend above.
                    if (agent.Commands is { Count: > 0 } commands) {
                        try {
                            await _server.ReportAgentCommandsAsync(agent.Id, commands);
                        } catch (Exception ex) {
                            LogReportCommandsFailed(ex, agent.Id);
                        }
                    }

                    // The server holds the open dialog in memory only, like the command list. The read
                    // loop reports changes meanwhile, and one can land before this replay, so the replay
                    // repeats until what it last sent is what the screen still shows.
                    if (agent.TerminalDialog is { } dialog) {
                        TerminalDialogDto? replayed = dialog;
                        await ReportTerminalDialogAsync(agent, replayed);

                        while (!Equals(agent.TerminalDialog, replayed)) {
                            replayed = agent.TerminalDialog;
                            await ReportTerminalDialogAsync(agent, replayed);
                        }
                    }

                    // No replay from here: the agent's cloud sink was asked to resync above, and
                    // it sends a reset ahead of the ring on the same ordered lane as live output.
                    break;
                } catch (Exception) when (attempt < ReRegisterMaxAttempts && !_shutdownCts.IsCancellationRequested) {
                    try {
                        await Task.Delay(ReRegisterRetryDelay, _time, _shutdownCts.Token);
                    } catch (OperationCanceledException) {
                        return;
                    }
                } catch (Exception ex) {
                    LogReRegisterFailed(ex, agent.Id);

                    break;
                }
            }
        }

        if (_attachments is { } attachments) await attachments.ReRegisterAsync();

        // NOTE: the settlement lost-ack re-delivery is deliberately NOT here — this hook runs inside the
        // registration bracket BEFORE readiness is restored, so CommandAckAsync would drop every ack. It
        // is wired to OnRegisteredHook instead, which runs post-MarkRegistered (IsReady == true).
    }

    static readonly TimeSpan StartupTimeout     = TimeSpan.FromSeconds(90);
    static readonly TimeSpan MinSessionLifespan = TimeSpan.FromSeconds(2);

    /// <summary>
    /// True when the agent process exited before establishing a real interactive
    /// session. We require both that output was actually received (the read loop
    /// observed at least one chunk) AND that the gap between spawn and the last
    /// output is at least <see cref="MinSessionLifespan"/>. The
    /// <paramref name="hasReceivedOutput"/> guard prevents a no-output process
    /// from being misclassified when the two stamps straddle a long pause.
    /// </summary>
    internal static bool IsStartupFailure(DateTime createdAt, DateTime lastOutputAt, bool hasReceivedOutput)
        => !hasReceivedOutput || lastOutputAt - createdAt < MinSessionLifespan;

    /// <summary>A <c>LaunchFailed</c> reason must never be forwarded empty. A
    /// verdict's <c>Reason</c> should never be blank in practice — every writer
    /// (<c>HandleMcpSurfaceViolation</c>, the bridge's reason-bearing reap callback) passes a coded
    /// string — but this is the general, defensive cover, keyed off a caller-supplied identifier for
    /// WHAT produced the blank reason (a type name today) rather than an exception specifically, so
    /// the same mapping also covers a pre-<c>StartAsync</c> factory failure's plain exception message
    /// if a future call site adopts it.</summary>
    internal static string MapLaunchFailureReason(string? reason, string fallbackSource) =>
        !string.IsNullOrWhiteSpace(reason)
            ? reason
            : AcpHostedAgentRuntimeFactory.FormatFallbackLaunchReason(fallbackSource); // single owner of the format

    static readonly HashSet<string> ValidEffortLevels = ["low", "medium", "high", "xhigh", "max"];

    /// <summary>When an unlinked launch stops being ordinary slowness and starts being worth saying
    /// out loud. A healthy codex links in about five seconds, so a minute is far past normal.</summary>
    static readonly TimeSpan SessionIdSlowWarnAfter = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan ExitedOutputGrace = TimeSpan.FromSeconds(2);

    static readonly TimeSpan SessionIdPollInterval = TimeSpan.FromSeconds(2);

    // Codex turn-start diagnostic: how long, and how often, to watch a hosted Codex reviewer's rollout for growth
    // after a round's input is delivered, so the daemon log can say whether Codex began a turn.
    // A working reviewer appends response items within seconds of starting; 2 minutes of silence
    // is the "received input, produced no turn" signature, not a slow-but-working reviewer.
    static readonly TimeSpan CodexTurnObserveInterval = TimeSpan.FromSeconds(2);
    static readonly TimeSpan CodexTurnObserveTimeout  = TimeSpan.FromMinutes(2);

    /// Locates the transcript a freshly spawned agent writes — Claude's project dir (by the session
    /// id the agent holds, else by cwd), Codex's rollout tree (by cwd and spawn time), Muse's log from
    /// its runtime's session or the launch's hosted-session marker. A vendor without a locator, or a
    /// launch whose transcript it could not tell apart from another session's, is a no-op.
    /// Best-effort background work, cancelled with the agent; it never blocks a launch.
    Task DetectSessionIdAsync(AgentInstance agent, string vendor, DateTime spawnedAtUtc) {
        Func<ISet<string>, (string SessionId, string Path)?>? locate = vendor.ToLowerInvariant() switch {
            "claude" => ClaudeTranscriptLocator(agent, spawnedAtUtc),
            "codex"  => CodexRolloutLocator(agent, spawnedAtUtc),
            "muse"   => _ => MuseHostedSessionLocator.TryLocate(
                _config.Home, _harnesses.Of<MuseHarness>().Paths, agent.Id, DateOnly.FromDateTime(_time.GetLocalNow().DateTime),
                (agent.Runtime as MuseMspHostedAgentRuntime)?.Session),
            _        => null,
        };
        if (locate is null) return Task.CompletedTask;

        Interlocked.Increment(ref _discoveryStarts);
        var task = RunDiscoveryAsync(agent, locate);
        agent.DiscoveryTask = task;
        return task;
    }

    /// An agent that already holds its session is found by that id: a resumed rollout predates the spawn. In a held
    /// tree every holder's rollout carries the same cwd and launches overlap, so an agent with a launch prompt takes
    /// the rollout that opens with it, and the other holders' sessions are passed over. A host's tree can become held
    /// after its discovery has started, so that is asked on every look.
    Func<ISet<string>, (string SessionId, string Path)?> CodexRolloutLocator(AgentInstance agent, DateTime spawnedAtUtc) {
        var sessions = CodexPathsFor(agent.Account).Sessions;

        if ((agent.VendorSession ?? agent.SessionId) is { } known)
            return _ => CodexSessionRolloutLocator.TryLocateSession(sessions, known);

        return ruledOut => {
            var neighbours = NeighbourSessions(agent, out var held);
            var opening    = held && !string.IsNullOrWhiteSpace(agent.Prompt) ? agent.Prompt : null;
            while (CodexSessionRolloutLocator.TryLocateWinner(sessions, agent.Worktree.Path, spawnedAtUtc, ruledOut, opening, PassedOver) is { } found) {
                if (!neighbours.Contains(found.SessionId)) return found;
                ruledOut.Add(found.Path);
            }

            return null;
        };

        void PassedOver(string rollout) {
            Interlocked.Increment(ref agent.OpeningMismatches);
            LogOpeningPassedOver(agent.Id, rollout);
        }
    }

    /// <summary>The canonical session ids of every other agent holding this agent's shared tree, live or ledgered.</summary>
    HashSet<string> NeighbourSessions(AgentInstance agent, out bool held) {
        var sessions = new HashSet<string>(StringComparer.Ordinal);
        held = false;
        if (SharedWorkspaceHolds.FindByPath(agent.Worktree.Path) is not { IsHeld: true } hold) return sessions;

        held = true;

        foreach (var holder in hold.Agents) {
            if (holder == agent.Id) continue;

            string?[] ids = _agents.TryGetValue(holder, out var live) ? SessionIdsOf(live)
                : TryReadLedger(holder) is { } entry ? [entry.SessionId, entry.VendorSession]
                : [];
            foreach (var id in ids)
                if (SessionIds.Canonical(id) is { } canonical) sessions.Add(canonical);
        }

        return sessions;
    }

    /// Null for an in-place agent with no session id: every Claude session in a borrowed folder
    /// shares its cwd, so a cwd match there could be the user's own session.
    Func<ISet<string>, (string SessionId, string Path)?>? ClaudeTranscriptLocator(AgentInstance agent, DateTime spawnedAtUtc) {
        var projectDir = ClaudePathsFor(agent.Account).ProjectDir(agent.Worktree.Path);

        if ((agent.VendorSession ?? agent.SessionId) is { } known)
            return _ => SessionTranscriptLocator.TryLocateSession(projectDir, known);

        if (agent.Work == WorkLocation.BorrowedCwd) {
            LogSessionIdUndiscoverable(agent.Id);

            return null;
        }

        return ruledOut => SessionTranscriptLocator.TryLocateWinner(projectDir, agent.Worktree.Path, spawnedAtUtc, ruledOut);
    }

    internal Task DetectSessionIdForTest(AgentInstance agent, DateTime spawnedAtUtc) => DetectSessionIdAsync(agent, agent.Vendor, spawnedAtUtc);

    internal Task RunDiscoveryForTest(AgentInstance agent, Func<ISet<string>, (string SessionId, string Path)?> locate) {
        var task = RunDiscoveryAsync(agent, locate);
        agent.DiscoveryTask = task;
        return task;
    }

    async Task RunDiscoveryAsync(AgentInstance agent, Func<ISet<string>, (string SessionId, string Path)?> locate) {
        try {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(
                agent.ReadCts.Token, agent.ExitedCts.Token, _shutdownCts.Token);
            var discovery = new TranscriptDiscovery(_time, SessionIdPollInterval);

            using var warnCts  = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            var       warnTask = WarnIfStillUnlinkedAsync(agent, warnCts.Token);

            try {
                await discovery.RunAsync(ruledOut => OwnTranscript(agent, locate(ruledOut), ruledOut), async winner => {
                    if (cts.IsCancellationRequested || agent.Status is "Completed" or "Failed") return;

                    // Mutation first, pulse second — and the pulse before any server call, which can
                    // stall on a reconnect and must never hold the app's status push hostage.
                    agent.SessionId ??= winner.SessionId;
                    agent.VendorSession ??= winner.SessionId;
                    agent.TranscriptPath = winner.Path;
                    FollowDiscoveredTranscript(agent, winner.SessionId, winner.Path);
                    // Claude's transcript opens with SessionStart's own record, which a kcap on PATH
                    // too old to send the notice still produces. A resumed one predates the spawn.
                    if (agent.BridgedSinceStart) NoteSessionStarted(agent);
                    UpdateLedgerSession(agent);
                    StartContinuationTakeover(agent);
                    StartHandoffTakeover(agent);
                    _statusNotifier.Pulse();
                    LogSessionIdDetected(agent.Id, winner.SessionId);

                    if (agent.IsServerSilent || cts.IsCancellationRequested || agent.Status is "Completed" or "Failed") return;
                    await _server.AppendAgentRunEventAsync(agent.Id, new AgentRunHeartbeat(winner.SessionId, agent.KcapSessionId));
                    if (TrySendAgentStatus(agent, agent.Status, winner.SessionId, out var detected)) await detected;
                }, cts.Token);
            } finally {
                warnCts.Cancel();
                await warnTask.ConfigureAwait(false);
            }
        } catch (Exception ex) {
            LogSessionIdDetectFailed(ex, agent.Id);
        }
    }

    /// <summary>Null for a transcript under a session other than the one the agent already holds: that is
    /// another session's file, and linking it would report that session as this agent's. Ruled out by
    /// path, so a locator that caches by path moves past it.</summary>
    (string SessionId, string Path)? OwnTranscript(AgentInstance agent, (string SessionId, string Path)? found, ISet<string> ruledOut) {
        if (found is not { } candidate || agent.SessionId is not { } own
         || SessionIds.Canonical(candidate.SessionId) == SessionIds.Canonical(own))
            return found;

        if (ruledOut.Add(candidate.Path)) LogForeignTranscriptSkipped(agent.Id, candidate.SessionId, own);

        return null;
    }

    /// <summary>Says, once and early, what the operator is otherwise left to infer from silence, and
    /// checks the process is still there. A live agent keeps its launch — a slow first turn or startup
    /// prompt still links once its transcript turns up — but one whose process is gone has its read
    /// ended, so it is reported with its exit code rather than shown running.</summary>
    async Task WarnIfStillUnlinkedAsync(AgentInstance agent, CancellationToken ct) {
        try {
            await Task.Delay(SessionIdSlowWarnAfter, _time, ct).ConfigureAwait(false);
        } catch (OperationCanceledException) {
            return;
        }

        if (agent.TranscriptPath is not null) return;

        LogSessionIdSlow(agent.Id, SessionIdSlowWarnAfter.TotalSeconds);
        if (Volatile.Read(ref agent.OpeningMismatches) is > 0 and var passedOver) LogOpeningNeverMatched(agent.Id, passedOver);

        await agent.Runtime.WaitForExitAsync(TimeSpan.Zero).ConfigureAwait(false);
        if (!agent.Runtime.HasExited) return;

        // The output may still end by itself, with the agent's last words in it; ct fires when it does.
        try {
            await Task.Delay(ExitedOutputGrace, _time, ct).ConfigureAwait(false);
        } catch (OperationCanceledException) {
            return;
        }

        LogExitFoundByLivenessCheck(agent.Id, agent.Runtime.ExitCode);
        try { await agent.ReadCts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { /* already torn down */ }
    }

    async Task RunHeartbeatLoopAsync(CancellationToken ct) {
        while (await _heartbeatTimer.WaitForNextTickAsync(ct)) {
            // Reap review-flow reviewers past their lifetime/idle backstop. Done
            // before the per-agent loop so a reaped reviewer isn't also heartbeated this tick. Reason
            // stamped on PendingEndReason so the end attribution is correct even if HandleStopAgent's
            // own end call loses to the read-loop's.
            // Retry killing any unconfirmed-death quarantined process,
            // draining those confirmed gone (frees admission). Single-flight (skips if a prior retry runs).
            _ = RetryQuarantineOnceAsync(ct);

            // Re-run the orphan reap — record pass is epoch-guarded (never
            // touches a current-incarnation live agent), env-marker scan reaps a prior incarnation's
            // recordless survivors. Fire-and-forget; single-flight; swallows its own faults.
            _ = ReapOrphansOnceAsync(ct);
            _ = SweepParticipantTombstonesAsync();

            // Selection is a snapshot; the DECISION is the claim each of these makes under the agent's
            // own fence (TryClaimReapAsync), which re-validates incarnation and — for the idle/wedge
            // rules — the activity generation this candidate was selected against. The end-reason stamp
            // moved in there with it: an aborted reap must not leave "reviewer_idle_expired" on a live
            // agent for whatever ends it later.
            // A Park candidate (a resumable reviewer past the short resumable idle bound)
            // routes to the PARK path — slot freed, Codex thread kept for resume; every reap rule keeps
            // flowing to the reap path unchanged. Both are fire-and-forget and contain their own faults.
            foreach (var candidate in FindReviewersToReap())
                _ = candidate.Park ? ParkReviewerAsync(candidate, _shutdownCts.Token) : ReapReviewerAsync(candidate);

            // PrivateLocal agents get no heartbeats and no stuck-Starting auto-stop (deny-all;
            // the local user is present and drives them directly).
            foreach (var agent in _agents.Values.Where(a => (a.Status is "Starting" or "Running") && !a.IsPrivate)) {
                // Detect agents stuck in "Starting" with no output
                if (agent.Status                         == "Starting" &&
                    _time.GetUtcNow().UtcDateTime - agent.LastOutputAt > StartupTimeout) {
                    LogAgentStuck(agent.Id, (_time.GetUtcNow().UtcDateTime - agent.LastOutputAt).TotalSeconds, agent.Runtime.Pid, agent.Runtime.HasExited);
                    agent.StopDetail ??= "agent_startup_timeout";
                    _ = HandleStopAgent(agent.Id);

                    continue;
                }

                if (agent.RegistrationRefused) continue;

                _ = _server.AppendAgentRunEventAsync(
                    agent.Id,
                    new AgentRunHeartbeat(agent.SessionId, agent.KcapSessionId)
                );
            }
        }
    }

    async Task RunDaemonHeartbeatLoopAsync(CancellationToken ct) {
        var loop = new DaemonHeartbeatLoop(_server, PingDeadline, _logger, _time);

        while (await _daemonHeartbeat.WaitForNextTickAsync(ct)) {
            // Defence in depth: TickAsync is intentionally total, but we
            // run as an unobserved background Task — guarding here keeps
            // the loop alive even if a future change accidentally lets an
            // exception escape the tick.
            try {
                await loop.TickAsync(ct);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                return;
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Heartbeat tick faulted — continuing loop");
            }
        }
    }

    async Task RunTokenRefreshLoopAsync(CancellationToken ct) {
        // A local installation is sent no bearer, so a token left in the store is never refreshed.
        if (_config.Profiles.Resolution.SendsNoBearer) return;

        var loop = new TokenRefreshLoop(new TokenStoreRefreshPort(_tokens, _config.Profiles.Name, ProactiveRefreshWindow), _logger, ProactiveRefreshMinInterval, _time);
        await RefreshUserSubjectAsync(ct);

        while (await _tokenRefresh.WaitForNextTickAsync(ct)) {
            // Defence in depth: TickAsync is intentionally total, but this runs as an
            // unobserved background Task — guard here so the loop survives even if a
            // future change lets an exception escape the tick.
            try {
                await loop.TickAsync(ct);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                return;
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Token refresh tick faulted — continuing loop");
            }

            await RefreshUserSubjectAsync(ct);
        }
    }

    async Task RunSpoolDrainLoopAsync(CancellationToken ct) {
        var loop = new SpoolDrainLoop(
            _configRoot,
            _http,
            _config.ServerUrl,
            new HookSpool(_configRoot, _time, _config.ServerUrl),
            new TranscriptSpool(_configRoot, _time, _config.ServerUrl),
            _logger,
            _time,
            onWhatsDoneRequested: SpawnWhatsDoneGenerator);

        while (await _spoolDrain.WaitForNextTickAsync(ct)) {
            // Defence in depth: TickAsync is intentionally total, but this runs as an
            // unobserved background Task — guard here so the loop survives even if a
            // future change lets an exception escape the tick.
            try {
                await loop.TickAsync(ct);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                return;
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Spool-drain tick faulted — continuing loop");
            }
        }
    }

    TitleResolveLoop BuildTitleResolveLoop() => new(
        SnapshotAgentsForTitles,
        (agentId, title) => { if (_agents.TryGetValue(agentId, out var agent)) SetResolvedTitle(agent, title); },
        new DisabledSessionTitles(_titleServer, IsDisabled),
        NativeTitleFor,
        GenerateTitleForAsync,
        PostGeneratedTitleAsync,
        _time,
        _logger);

    internal Task<bool> PostGeneratedTitleAsync(string sessionId, string title, CancellationToken ct) =>
        IsDisabled(sessionId) ? Task.FromResult(false) : _server.UpdateTitleAsync(sessionId, title, ct);

    /// Builds and publishes the loop without starting its timer, so a test can drive its ticks.
    internal TitleResolveLoop PublishTitleLoopForTest() => _titleLoop = BuildTitleResolveLoop();

    async Task RunTitleResolveLoopAsync(CancellationToken ct) {
        var loop = BuildTitleResolveLoop();
        _titleLoop = loop;

        while (await _titleResolve.WaitForNextTickAsync(ct)) {
            // Defence in depth: TickAsync is intentionally total, but this runs as an
            // unobserved background Task — guard here so the loop survives even if a
            // future change lets an exception escape the tick.
            try {
                await loop.TickAsync(ct);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                return;
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Title resolve tick faulted — continuing loop");
            }
        }
    }

    /// A private agent's contract is "no per-agent server calls", so its view carries no session
    /// id: the resolver then never polls or pushes for it and only the local lanes apply. A session
    /// a person disabled gets the same: its deletion reads as a server with no title, and the loop
    /// would generate one and send it.
    internal IReadOnlyList<TitleAgentView> SnapshotAgentsForTitles() =>
        [.. _agents.Values.Select(a => new TitleAgentView(
            a.Id, a.Vendor, a.ResumedFrom is { } launch ? launch.Prompt : a.Prompt,
            a.IsServerSilent || RunsDisabledSession(a) ? null : a.SessionId ?? (a.Runtime as IAcpTranscriptSource)?.AcpSessionId,
            a.TranscriptPath, a.CreatedAt, a.StartTitle, Resumed: a.ResumedFrom is not null))];

    /// <summary>Whether a person disabled the session this agent runs, whose recorder knows nothing of what else the
    /// daemon sends for it.</summary>
    bool RunsDisabledSession(AgentInstance agent) => SessionIdsOf(agent).Any(IsDisabled);

    /// <summary>Whether a person disabled a session this agent ran, by whatever still knows of it: the caller, the agent
    /// while it lives, and its ledger entry once it doesn't.</summary>
    bool RanDisabledSession(string agentId, string? sessionId) =>
        IsDisabled(sessionId)
     || _agents.TryGetValue(agentId, out var agent) && RunsDisabledSession(agent)
     || (ResumeLedger?.TryRead(agentId) ?? ParticipantLedger?.TryRead(agentId)) is { } entry && (IsDisabled(entry.SessionId) || IsDisabled(entry.VendorSession));

    bool IsDisabled(string? session) => session is not null && DisabledSessions.IsDisabledByPerson(session, _config.ConfigRoot);

    /// <summary>Every id this agent's session goes by, an ACP agent's being known only to its runtime.</summary>
    static string?[] SessionIdsOf(AgentInstance agent) =>
        [agent.SessionId, agent.VendorSession, agent.ResumedSessionId, (agent.Runtime as IAcpTranscriptSource)?.AcpSessionId, .. agent.MovedTo.Keys];

    internal static HarnessTitlePost? NativeTitleFor(TitleAgentView agent) =>
        agent is { Vendor: "claude", TranscriptPath: { } path } && ClaudeNativeTitle.TryExtractWithKind(path) is { } title
            ? new HarnessTitlePost(title.Title, title.IsRename ? HarnessTitleKind.Rename : HarnessTitleKind.Auto, title.IsRename ? title.ChangedAt : null)
            : null;

    internal async Task<string?> GenerateTitleForAsync(TitleAgentView agent, CancellationToken ct) {
        if (_config.LocalRoot is { } root && !LocalIntelligenceGate.For(_configRoot, root).Allows(_config.ServerUrl)) {
            _logger.LogInformation("Not generating a title for {AgentId}: {Reason}", agent.Id, LocalIntelligenceGate.NotSetUp);

            return null;
        }

        var result = await TitleGeneration.GenerateAsync(
            agent.Prompt!, null, _time, msg => _logger.LogDebug("Title generation ({AgentId}): {Message}", agent.Id, msg),
            _config.Profiles.Effective, _harnesses, _configRoot,
            vendor: agent.Vendor, ct: ct);

        return result?.Result;
    }

    /// <summary>The bridge is up and the kcap handed to agents is this daemon's own, so it has <c>mcp context</c>.</summary>
    /// <summary>Links an exiting owner kept for agents that still named its tree, by resolved tree path.</summary>
    readonly List<(string Tree, Action Unlink)> _keptTreeLinks = [];

    /// <summary>Removes the links kept for <paramref name="path"/> once no agent but <paramref name="exiting"/> names it,
    /// or hands them to the workspace that now holds it.</summary>
    async Task ReleaseKeptTreeLinksAsync(string path, string exiting) {
        var tree = CanonicalPath.Resolve(path);
        List<Action> due;
        lock (_keptTreeLinks) {
            if (!_keptTreeLinks.Any(k => PathComparison.Equal(k.Tree, tree))) return;
        }

        if (NamesWorktree(path, except: exiting)) return;

        lock (_keptTreeLinks) {
            due = [.. _keptTreeLinks.Where(k => PathComparison.Equal(k.Tree, tree)).Select(k => k.Unlink)];
            _keptTreeLinks.RemoveAll(k => PathComparison.Equal(k.Tree, tree));
        }

        foreach (var unlink in due) {
            if (SharedWorkspaceHolds.IsHeld(path)) await SharedWorkspaces.DeferTreeCleanupAsync(path, unlink);
            else unlink();
        }
    }

    AgentPostureEnforcement? PostureEnforcementOf(AgentInstance agent) =>
        _runtimeFactories.TryGetValue(agent.Vendor, out var factory) ? factory.PostureEnforcement : null;

    bool ContextServerReady() => _permissionBridge.BaseUrl is not null && _config.OwnCliKnown;

    ContextBridge? MintContextBridge(string agentId, AgentActivityClock clock) {
        if (_permissionBridge.BaseUrl is null) return null;

        var url = _permissionBridge.RegisterContextToken(agentId, _server.ReadContextLogAsync, clock, _server.PostGroupChatReplyAsync);
        try {
            return new ContextBridge(url, ContextBridgeFiles.Write(_pidRecordRoot, url));
        } catch {
            _permissionBridge.RevokeContextToken(url);
            throw;
        }
    }

    /// <summary>Deletes the context bridge files and server configs an earlier run left; their tokens died with it.</summary>
    internal void SweepContextLeftovers() {
        ContextBridgeFiles.DeleteLeftovers(_pidRecordRoot);
        ContextServerConfigFiles.DeleteLeftovers(_pidRecordRoot);
    }

    void RetireContextBridge(ContextBridge? bridge, ContextServerLaunch? server) {
        if (server is not null) ContextServerConfigFiles.Delete(server);
        if (bridge is null) return;

        _permissionBridge.RevokeContextToken(bridge.Url);
        ContextBridgeFiles.Delete(bridge.File);
    }

    async Task CleanupAgentAsync(string agentId) {
        // Claim the single-flight teardown BEFORE removing the agent from _agents.
        // TryGetValue (not TryRemove) keeps the agent COUNTED in ActiveCount for the whole teardown, so a
        // concurrent launch can't observe an under-counted EffectiveCount mid-teardown and over-admit
        // (the P2 admission race). The CompareExchange latch on the SAME instance guarantees exactly one
        // teardown even if the launch-catch and the read-loop's finally race here.
        if (!_agents.TryGetValue(agentId, out var agent)) return;
        if (Interlocked.CompareExchange(ref agent.CleanupStarted, 1, 0) != 0) return;

        // The reviewer process has exited by the time we get here (this runs off the read-loop's exit
        // path), so revoke its bridge token now — after any final submit_review_result was served.
        if (agent.ReviewerBridgeToken is { } reviewerToken) {
            try { _permissionBridge.RevokeReviewerToken(reviewerToken); } catch (Exception ex) { LogCleanupStepFailed(ex, "revoking reviewer bridge token", agentId); }
        }

        RetireContextBridge(agent.ContextBridge, agent.ContextServer);

        // Wake any attached local clients blocked on the user's stdin so they can flush the
        // last output and send Exited (the agent is going away). The exit code is already
        // captured on agent.Runtime, so disposing it below doesn't lose it.
        try { await agent.ExitedCts.CancelAsync(); } catch { /* best-effort */ }

        // Each cleanup step is best-effort so later steps still run
        try { await agent.Runtime.DisposeAsync(); } catch (Exception ex) { LogCleanupStepFailed(ex, "disposing process", agentId); }

        // After the dispose, never before it: the runtime's last envelopes are recorded on its way
        // out, and completing the journal first would drop them.
        if (agent.Journal is { } journal) {
            try { await journal.CompleteAsync(); } catch (Exception ex) { LogCleanupStepFailed(ex, "completing transcript journal", agentId); }
        }

        // Before the project link goes. Finalization has done this already on every path but a failed launch's.
        if (_recorder is { } recorder) await recorder.FinishAgentAsync(agentId, RecordingDrainBudget);

        // One decision for every step below, read under the ledger lock: a shutdown's mark that took the lock before the
        // latch has set its flag by now, and one that takes it after sees the latch and keeps nothing.
        bool keepsResumeState;
        lock (_ledgerLock) keepsResumeState = agent.KeepsResumeState;

        // The launcher's teardown deletes the MCP config and the vendor's project link, which a
        // pending resume still needs. A tree a shared workspace holds keeps its link for the guests
        // running there until the workspace is finished with it; a tree another agent still names keeps
        // it until the last agent naming the tree tears down, since a shared guest never unlinks a tree.
        if (!keepsResumeState && _launchers.TryGetValue(agent.Vendor, out var launcher)) {
            try {
                if (agent.Work == WorkLocation.OwnedWorktree && SharedWorkspaceHolds.IsHeld(agent.Worktree.Path)) {
                    launcher.CleanupKeepingTreeLinks(agent);
                    await SharedWorkspaces.DeferTreeCleanupAsync(agent.Worktree.Path, () => launcher.CleanupTreeLinks(agent));
                } else if (agent.Work == WorkLocation.OwnedWorktree && NamesWorktree(agent.Worktree.Path, except: agentId)) {
                    launcher.CleanupKeepingTreeLinks(agent);
                    lock (_keptTreeLinks) _keptTreeLinks.Add((CanonicalPath.Resolve(agent.Worktree.Path), () => launcher.CleanupTreeLinks(agent)));
                } else {
                    launcher.Cleanup(agent);
                }
            } catch (Exception ex) { LogCleanupStepFailed(ex, "launcher.Cleanup", agentId); }
        }

        if (!keepsResumeState) {
            ReleaseResumeState(agent.Vendor, agentId);
            try { await ReleaseKeptTreeLinksAsync(agent.Worktree.Path, agentId); } catch (Exception ex) {
                LogCleanupStepFailed(ex, "removing kept tree links", agentId);
            }
        }

        // Only a daemon-created tree no shared workspace holds is removed; a borrowed or in-place cwd is the user's
        // checkout. A pending resume keeps everything the successor daemon resumes from, its holds included. The last
        // holder of a released workspace removes the workspace's tree instead.
        bool? worktreeRemoved = null;

        if (!keepsResumeState) {
            try {
                worktreeRemoved = await SharedWorkspaces.LeaveAsync(agentId, () => RemoveUnlessHeldAsync(agent.Work, agent.Worktree, agentId));
            } catch (Exception ex) { LogCleanupStepFailed(ex, "removing worktree", agentId); }
        }

        if (!keepsResumeState) {
            try { _attachmentStore.Remove(agentId); } catch (Exception ex) { LogCleanupStepFailed(ex, "removing attachments", agentId); }
        }

        // Confirm the process is actually gone before dropping its PID
        // record. Prove "still ours" with the STORED spawn identity — NEVER a freshly-recaptured token:
        // if the child exited and its pid was recycled, a re-capture would adopt the unrelated process's
        // identity and the heartbeat would later kill it. Quarantine ONLY when the pid is alive AND still
        // matches the stored identity (a stuck child of ours) — retain the record + count it against
        // admission (fail closed) so the heartbeat retries the kill to confirmed death. A dead pid, a
        // recycled pid (proven mismatch), or an agent with no captured identity → confirmed gone, delete
        // the record. Add to quarantine BEFORE removing from _agents so EffectiveCount never dips
        // (Activeized→quarantined is count-preserving).
        var pid = agent.Runtime.Pid;
        // Quarantine (retain + count) when the child may still be OURS-and-alive: a stored identity that
        // still matches (true) OR is uncomparable (null — unreadable/foreign token). Delete only on a
        // proven-gone pid: dead, a conclusive recycle (MatchesTri == false), or an agent that was never
        // identified. Collapsing the uncomparable case to "gone" would drop a live child's record.
        if (keepsResumeState) {
            // The record stays for the successor daemon.
        } else if (agent.StartIdentity is { } startIdentity
            && ProcessIdentity.IsAlive(pid)
            && ProcessIdentity.MatchesTri(pid, startIdentity) != false) {
            _quarantine?.Add(new AgentKillQuarantine.Entry(
                agent.Id, pid, startIdentity, agent.Kind.ToString(), agent.CreatedAt, agent.FlowRunId, agent.FlowRole));
            _logger.LogWarning(
                "Agent {AgentId} (pid {Pid}) still alive after teardown — quarantined for heartbeat kill-retry", agent.Id, pid);
        } else {
            DeletePidRecord(agentId); // confirmed dead / conclusively recycled pid / never-identified
        }

        if (!keepsResumeState) DeleteLedger(agentId);

        // Now drop the agent from the live registry — after a surviving child is already in quarantine,
        // so a concurrent launch never sees EffectiveCount transiently under-count this agent.
        WithdrawAndUnpublish(agentId);

        // Skip server unregister during shutdown — _ct is cancelled and the call
        // would throw TaskCanceledException. The server detects the daemon
        // disconnection through SignalR's transport-level signals. Filtered
        // catch covers the residual race where shutdown fires mid-call.
        // PrivateLocal agents were never registered, so never unregister them (deny-all).
        if (!agent.IsServerSilent && !_shutdownCts.IsCancellationRequested) {
            try { await _server.AgentUnregisteredAsync(agentId, StopReasonCode(agent), worktreeRemoved); } catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested) { } catch (Exception ex) {
                LogCleanupStepFailed(ex, "unregistering", agentId);
            }
        } else if (!_shutdownCts.IsCancellationRequested) {
            // The server still counts a server-silent agent's slot, and no unregister will free it.
            await SendStatusReportNowAsync();
        }
    }

    /// <summary>Why this daemon ended the agent, for a flow driver to read beside its stop code: the code of the
    /// runtime's own termination verdict — the part before any colon, since some verdicts append free text the
    /// server must not echo to a driver — else why this daemon stopped it on its own, else the end reason a
    /// stop or reap stamped, such as <c>agent_stopped</c>. Null for an agent that exited on its own.</summary>
    internal static string? StopReasonCode(AgentInstance agent) {
        if (agent.Runtime is not ITerminationVerdictSource source || source.ReadVerdict() is not { } verdict)
            return agent.StopDetail ?? (agent.PendingEndReason is "agent_exited" or "" ? null : agent.PendingEndReason);

        var colon = verdict.Reason.IndexOf(':');
        var code  = (colon < 0 ? verdict.Reason : verdict.Reason[..colon]).Trim();

        return code.Length == 0 ? null : code;
    }

    /// <summary>How long the whole shutdown report may take, across every agent. A shutdown that waits
    /// on the server is a shutdown that can be killed mid-teardown, so this bounds the pass rather
    /// than each call: agents past the ceiling go unreported, and the server is left to infer their
    /// ending from the transport drop.</summary>
    internal TimeSpan ShutdownReportBudget { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The reason stamped on a run this daemon ended by going away, distinct from the user
    /// asking it to stop — the two look identical downstream otherwise.</summary>
    internal const string DaemonShutdownStopReason = "daemon_shutdown";

    /// <summary>Reports every live agent as ended, on its own budget and its own token: by the time
    /// this runs <c>_shutdownCts</c> is cancelled, and passing that token would cancel every call
    /// before it left. Best-effort throughout — teardown continues whatever this manages to say.</summary>
    async Task ReportAgentsEndedForShutdownAsync() {
        // Only agents this teardown still owns. One whose own finalizer already ran has reported its
        // real ending and is waiting on cleanup; reporting it again would append a second stop event
        // over the top of a truer one and race that finalizer's unregister.
        var live = _agents.Values.Where(a => a is { IsServerSilent: false, ResumePending: false, Status: "Starting" or "Running" }).ToList();

        if (live.Count == 0) return;

        using var budget = new CancellationTokenSource(ShutdownReportBudget, _time);

        LogShutdownReportStarted(live.Count, ShutdownReportBudget.TotalSeconds);

        foreach (var agent in live) {
            if (budget.IsCancellationRequested) {
                LogShutdownReportBudgetExpired(agent.Id);

                return;
            }

            // Not Completed: this daemon killed the child, whatever it was in the middle of, and a
            // run reported as completed is a failure classified as success. The reason carries the
            // distinction from a run that failed on its own.
            SetAgentStatus(agent, "Failed");

            bool kept;
            lock (_ledgerLock) kept = agent.PendingEndReason == StoppedKeepingSessionReason;

            try {
                await _server.ReportAgentEndedForShutdownAsync(
                    agent.Id, agent.SessionId, "Failed", DaemonShutdownStopReason, agent.Runtime.ExitCode, _config.InstanceId, budget.Token,
                    kept ? KeptSessionStopDetail : null)
                    .WaitAsync(budget.Token);

                LogShutdownReported(agent.Id);
            } catch (OperationCanceledException) {
                LogShutdownReportBudgetExpired(agent.Id);

                return;
            } catch (Exception ex) {
                LogShutdownReportFailed(ex, agent.Id);
            }
        }
    }

    /// <summary>Beside the shutdown's report, so it adds nothing to the exit budget, and after the agents have stopped, so
    /// it takes their last lines. What resumes keeps its claim for the next daemon.</summary>
    async Task StopRecordingAsync() {
        if (_recorder is not { } recorder) return;

        try {
            await recorder.StopAsync(agentId => !_agents.TryGetValue(agentId, out var agent) || agent.ResumePending, CancellationToken.None);
            await recorder.DisposeAsync();
        } catch (Exception ex) {
            LogDisposeStepFailed(ex, "recording");
        }
    }

    int _shutdownAnnounced;

    bool ShutdownAnnounced => Volatile.Read(ref _shutdownAnnounced) == 1;

    /// <summary>Why this daemon is going, as its shutdown notice says.</summary>
    internal string ShutdownReason { get; set; } = "shutdown";

    /// <summary>The first step of a shutdown: from here the daemon refuses input and launches, and the server, told so,
    /// routes it nothing more. Once only.</summary>
    internal async Task AnnounceShutdownAsync() {
        if (Interlocked.Exchange(ref _shutdownAnnounced, 1) == 1) return;

        await _server.ReportDaemonShuttingDownAsync(new DaemonShutdownReport(ShutdownReason, ShutdownIntent == ShutdownIntent.KeepAgents));
    }

    public virtual async ValueTask DisposeAsync() {
        if (Interlocked.Exchange(ref _disposeOnce, 1) != 0) return;

        Interlocked.Increment(ref _disposeBodyRuns);

        // Faultable awaits below are each contained + logged individually so one failure can't
        // skip its siblings or the mandatory resource release in the finally — a disposal path
        // must never throw into DI teardown (NativeAOT: unhandled → abort()).
        try {
            // Close the execution lane to new work FIRST — before anything else, and without waiting for
            // anything. Order matters: cancelling the shutdown token below releases whatever the in-flight item
            // was waiting on (a consent prompt, say), and if the lane were still open at that moment it would
            // simply move on to the queued per-agent stops and run them against children the teardown below is
            // already killing. Closing the door first is what makes the supersession deterministic rather than a
            // race. The drain and the terminal settlement of accepted sequenced items happen in the processor's
            // own DisposeAsync at the very end of this method.
            Processor?.StopAcceptingForShutdown();

            // Before any agent is stopped or kept, and before the token below cuts the server calls short.
            try {
                await AnnounceShutdownAsync();
            } catch (Exception ex) {
                LogDisposeStepFailed(ex, "shutdown-notice");
            }

            try {
                await _shutdownCts.CancelAsync();
            } catch (ObjectDisposedException) {
                // Already torn down elsewhere — nothing left to cancel.
            } catch (Exception ex) {
                // A registered cancellation callback that throws faults the returned task
                // (AggregateException per the CTS contract) even though the cancel itself
                // succeeded. Uncontained, that fault would skip the processor drain and ALL
                // child termination/cleanup below — and the run-once guard means the DI pass
                // can never retry, stranding live child processes. Log and continue.
                LogDisposeStepFailed(ex, "shutdown-cancel");
            }

            try {
                await DrainHandoffTakeoversAsync();
            } catch (Exception ex) {
                LogDisposeStepFailed(ex, "handoff-takeovers");
            }

            // Before the hub is disposed (DaemonRunner disposes it after this method returns):
            // close admission, then end every pump, including one whose read loop is mid-drain.
            try {
                CloudTerminalSink[] sinks;

                lock (_cloudSinksLock) {
                    _cloudSinksClosed = true;
                    sinks             = [.. _cloudSinks];
                }

                await Task.WhenAll(sinks.Select(s => s.StopAsync(TimeSpan.Zero)));
            } catch (Exception ex) {
                LogDisposeStepFailed(ex, "cloud-sinks");
            }

            // Drain and settle the execution lane BEFORE the child-teardown snapshot below. The token
            // cancellation above aborts a consent-parked launch promptly, but a launch that already
            // passed consent keeps running to registration — and if the lane settled AFTER the
            // enumeration, that late-registered child would miss teardown and survive graceful
            // shutdown (the next-boot PID scan is a recovery backstop, not a substitute). The
            // supersession semantics are unaffected: _closed was set first, so every queued item
            // still settles (sequenced) or discards (un-sequenced) in the drain arm regardless of
            // when the drain runs.
            try {
                if (Processor is { } lane) await lane.DisposeAsync();
            } catch (Exception ex) {
                LogDisposeStepFailed(ex, "processor-drain");
            }

            // A verdict judged off the lane talks to the hub, which DaemonRunner disposes after this method returns.
            try {
                await ReadinessJudged().WaitAsync(ReadinessJudgedShutdownWait, _time);
            } catch (Exception ex) {
                LogDisposeStepFailed(ex, "readiness-verdicts");
            }

            await StopAgentsForShutdownAsync([.. _agents.Values.Where(a => a.Status is "Starting" or "Running")]);

            // Children are gone; tell the server so before the registry is torn down. Without this the
            // daemon's whole account of a shutdown is the transport dropping, which says a daemon went
            // away but nothing about the agents it was hosting — and a successor daemon reconnecting
            // under the same name re-binds those retained entries onto its own connection, leaving
            // sessions the surface still composes into and a Stop that has nothing to act on.
            var recording = StopRecordingAsync();

            await ReportAgentsEndedForShutdownAsync();
            await recording;

            foreach (var agentId in _agents.Keys.ToList()) {
                try {
                    await CleanupAgentAsync(agentId);
                } catch (Exception ex) {
                    LogCleanupStepFailed(ex, "final cleanup", agentId);
                }
            }
        } finally {
            // Mandatory release — runs even if a step above threw, each step individually
            // guarded so one failure can't skip the rest.
            try {
                lock (_subagentExpiryLock) {
                    _subagentExpiryDisposed = true;
                    _subagentExpiry.Dispose();
                }
            } catch (Exception ex) {
                LogDisposeStepFailed(ex, "subagent-expiry");
            }

            try {
                lock (_quietTurnLock) {
                    _quietTurnDisposed = true;
                    _quietTurn.Dispose();
                }
            } catch (Exception ex) {
                LogDisposeStepFailed(ex, "quiet-turn");
            }

            try {
                _heartbeatTimer.Dispose();
                _daemonHeartbeat.Dispose();
                _tokenRefresh.Dispose();
                _spoolDrain.Dispose();
                _titleResolve.Dispose();
            } catch (Exception ex) {
                LogDisposeStepFailed(ex, "timers");
            }

            // The execution lane was drained and settled above, before the child-teardown snapshot;
            // this second call is a no-op (DisposeAsync is idempotent) kept as belt-and-braces for
            // any future early-return path added between the two.
            try {
                if (Processor is { } proc) await proc.DisposeAsync();
            } catch (Exception ex) {
                LogDisposeStepFailed(ex, "processor");
            }

            SharedWorkspaces.Dispose();

            // LAST: the shutdown CTS is disposed only after every token-dependent step above
            // (the agent-teardown loop, the lane drain and the timer-driven loops all use its
            // token). It stays readonly — the run-once guard, not a null-swap, is what makes
            // this safe against the structural double dispose.
            try {
                _shutdownCts.Dispose();
            } catch (Exception ex) {
                LogDisposeStepFailed(ex, "shutdown-cts");
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "AgentOrchestrator dispose step '{Step}' failed; continuing shutdown")]
    partial void LogDisposeStepFailed(Exception ex, string step);

    /// <summary>
    /// Extracts readable text from the terminal output buffer by decoding UTF-8
    /// and stripping ANSI escape sequences. Returns the last ~500 chars to keep
    /// the error message reasonable for the UI snackbar.
    /// </summary>
    static string ExtractTerminalText(TerminalOutputBuffer buffer) {
        var chunks = buffer.GetAll();

        if (chunks.Count == 0) {
            return "";
        }

        var combined = new byte[chunks.Sum(c => c.Length)];
        var offset   = 0;

        foreach (var chunk in chunks) {
            Buffer.BlockCopy(chunk, 0, combined, offset, chunk.Length);
            offset += chunk.Length;
        }

        var raw     = Encoding.UTF8.GetString(combined);
        var cleaned = StripAnsiRegex().Replace(raw, "").Trim();

        return cleaned.Length > 500 ? cleaned[^500..] : cleaned;
    }

    // ── LoggerMessage source-generated methods ────────────────────────────

    // Vendor belongs on the same line as the model: without it, a model that does not belong to the
    // launched vendor is only visible by correlating with a later runtime line, and PTY vendors emit
    // no such line at all.
    [LoggerMessage(Level = LogLevel.Information, Message = "Re-advertising unattended vendor capabilities ({Reason}): {Versions}")]
    static partial void LogReAdvertising(ILogger logger, string reason, string versions);

    [LoggerMessage(Level = LogLevel.Information, Message = "Codex transport resolution {Generation}: switch {SwitchOn}, platform default {ByDefault}, app-server {Active} {InactiveReason}")]
    static partial void LogCodexResolution(ILogger logger, long generation, bool switchOn, bool byDefault, bool active, string inactiveReason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Experimental settings unreadable ({Problem}); keeping the committed Codex transport")]
    static partial void LogUnreadableSettings(ILogger logger, string problem);

    [LoggerMessage(Level = LogLevel.Information, Message = "Launching agent {AgentId} for {Repo} (vendor={Vendor}, effort={Effort}, model={Model})")]
    partial void LogLaunching(string agentId, string repo, string vendor, string effort, string? model);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refusing unattended agent {AgentId}: {Origin} is outside the profile's capture scope")]
    partial void LogLaunchOutOfCaptureScope(string agentId, string origin);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refusing unattended agent {AgentId}: the profile's capture scope could not be read")]
    partial void LogLaunchCaptureScopeUnreadable(string agentId);

    /// <summary>
    /// The refusal for an unattended launch whose originating checkout falls outside the profile's
    /// capture scope, or null to proceed. Only the daemon's own log names the checkout; what
    /// reaches the server does not.
    /// </summary>
    async Task<CommandOutcome?> RefuseOutOfCaptureScopeAsync(string agentId, string? origin) {
        var (profile, readable) = await CurrentCaptureProfileAsync();

        // A config that could not be read is not evidence that nothing is scoped. Proceeding on
        // an empty profile here would let a transient read error open the gate on exactly the
        // checkout an existing list was excluding.
        if (!readable) {
            LogLaunchCaptureScopeUnreadable(agentId);
            await _server.LaunchFailedAsync(agentId, AgentCaptureScope.UnreadableReason);

            return new CommandOutcome(
                CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
        }

        if (!AgentCaptureScope.Configured(profile)) return null;
        if (!AgentCaptureScope.IsOutOfScope(origin, profile, _config.Home, _config.ConfigRoot, _config.ServerUrl)) return null;

        LogLaunchOutOfCaptureScope(agentId, origin ?? "");
        await _server.LaunchFailedAsync(agentId, AgentCaptureScope.RefusalReason);

        return new CommandOutcome(
            CommandOutcomeKind.LaunchRejected, agentId, RejectReason: CommandRejectedReason.Semantic);
    }

    /// <summary>
    /// The capture lists as they stand now, read per launch rather than taken from the resolution
    /// the daemon booted with. A daemon outlives its config, and a list added while one is running
    /// has to bind to the next launch rather than the next restart —
    /// <see cref="ProfileContext.Snapshot"/> says the same of any setting a long-lived process must
    /// observe. Launches are rare enough for a disk read; the hook path this shares rules with is
    /// the one that cannot afford one.
    /// <para>Returns <c>Readable: false</c> for a config that exists and cannot be understood, and
    /// the caller refuses the launch on it. Unknown lists are not absent lists: reading them as
    /// empty would turn a corrupt or unreadable config into an open gate on exactly the checkout
    /// an existing entry was excluding.</para>
    /// </summary>
    async Task<(Profile? Profile, bool Readable)> CurrentCaptureProfileAsync() {
        // One parse, with the outcome carried out of it. A config that exists and cannot be read
        // or understood loads as an empty profile, which is indistinguishable from one that scopes
        // nothing — so the distinction has to come from the load itself rather than from a
        // pre-check, which could only ever cover the failures it happened to anticipate.
        var (outcome, snapshot) = await AppConfig.TryLoadProfileConfig(_config.ConfigRoot);

        if (outcome == ProfileConfigLoad.Unreadable) return (null, false);

        return (snapshot.Profiles.GetValueOrDefault(_config.Profiles.Name) ?? _config.Profiles.Effective, true);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Vendor '{Vendor}' cannot apply a requested model; launching with its default and reporting no model instead of '{RequestedModel}', so the dashboard and analytics are not told a model is live that isn't.")]
    partial void LogModelSelectionUnsupported(string vendor, string requestedModel);

    [LoggerMessage(Level = LogLevel.Information, Message = "Launch {AgentId}: '{Vendor}' does not take the reserved context server; its context tools are ignored")]
    partial void LogContextToolsIgnored(string agentId, string vendor);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} spawned (PID={Pid}, worktree={Worktree}, vendor={Vendor})")]
    partial void LogAgentSpawned(string agentId, int pid, string worktree, string vendor);

    [LoggerMessage(
        Level   = LogLevel.Warning,
        Message = "Interactive Codex agent {AgentId} launched with sandbox={Sandbox} approval={Approval}: "
                + "kcap approval prompts will never appear for this agent and/or it can reach outside its worktree")]
    partial void LogBridgeDefeatingPosture(string agentId, string sandbox, string approval);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} exited with code {ExitCode}")]
    partial void LogAgentExited(string agentId, int? exitCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Output of agent {AgentId} ended while its process is still running; tearing the agent down")]
    partial void LogOutputEndedWhileRunning(string agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stopping agent {AgentId}")]
    partial void LogStopping(string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Detached sequenced execution for agent {AgentId} faulted — the processor's own lane already settled this as a terminal answer; this is fault-observation logging only, not a missed settlement")]
    partial void LogDetachedCommandFault(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not tell the server that the un-sequenced launch for agent {AgentId} was refused by a shutting-down execution lane — the daemon is exiting and the server's reconciliation lanes are the backstop")]
    partial void LogRefusedLaunchNotifyFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Un-sequenced stop for agent {AgentId} refused by a shutting-down execution lane — daemon teardown supersedes it (no reply surface exists for this command)")]
    partial void LogUnsequencedStopRefused(string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not build the explicit reviewer-model resolved report for agent {AgentId} (vendor {Vendor}, launch model {LaunchModel}) — no resolver or model no longer resolves; skipping the report (the server will fail the attempt closed)")]
    partial void LogExplicitReviewerModelUnreportable(string agentId, string vendor, string launchModel);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to build the approval-policy snapshot for agent {AgentId}; launching without one (permissions fall back to prompting)")]
    partial void LogPolicySnapshotBuildFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Approval-policy snapshot for agent {AgentId} is degraded: {FirstDegradation}")]
    partial void LogPolicySnapshotDegraded(string agentId, string firstDegradation);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to refresh borrowed-checkout snapshot for agent {AgentId}; rejecting the round and terminating the reviewer")]
    partial void LogBorrowedSnapshotRefreshFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "SendInput received for agent {AgentId} (vendor={Vendor}, chars={Chars}, attachments={Attachments})")]
    partial void LogSendInputReceived(string agentId, string vendor, int chars, int attachments);

    [LoggerMessage(Level = LogLevel.Information, Message = "SendInput delivered to agent {AgentId}'s {Vendor} runtime ({Chars} chars)")]
    partial void LogSendInputDelivered(string agentId, string vendor, int chars);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SendInput dropped: agent {AgentId}'s {Vendor} runtime did not take the write ({Reason})")]
    partial void LogSendInputDeliveryFailed(Exception ex, string agentId, string vendor, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Could not report the dropped input for agent {AgentId} ({Reason})")]
    partial void LogSendInputRejectReportFailed(Exception ex, string agentId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Attachment {AttachmentId} for agent {AgentId} unavailable: {Error}")]
    partial void LogAttachmentFetchFailed(string agentId, string? attachmentId, string? error);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Failed launch for agent {AgentId} left its attachment directory to the live incarnation holding that id")]
    partial void LogAttachmentsLeftToLiveAgent(string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SendInput dropped: agent {AgentId} cannot take attachments ({Detail})")]
    partial void LogSendInputAttachmentsRefused(string agentId, string detail);

    [LoggerMessage(Level = LogLevel.Information, Message = "SendInput dropped: agent {AgentId} ({Vendor}) takes that slash command from its terminal only")]
    partial void LogSendInputTerminalOnlyCommand(string agentId, string vendor);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SendInput dropped: agent {AgentId} not found on this daemon ({KnownAgents} agents registered)")]
    partial void LogSendInputUnknownAgent(string agentId, int knownAgents);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SendInput dropped: agent {AgentId} is private — server-origin input is ignored")]
    partial void LogSendInputPrivateAgent(string agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "SendInput {DispatchId} for agent {AgentId} resent while its first copy is still being delivered; ignored")]
    partial void LogSendInputDuplicateInFlight(string agentId, Guid dispatchId);

    [LoggerMessage(Level = LogLevel.Information, Message = "SendInput {DispatchId} for agent {AgentId} resent after it was taken; acknowledging again without typing it")]
    partial void LogSendInputDuplicateTaken(string agentId, Guid dispatchId);

    [LoggerMessage(Level = LogLevel.Information, Message = "SendInput to agent {AgentId} is a quit command; {Vendor} has no TUI to interpret it, stopping the agent instead of forwarding")]
    partial void LogSendInputQuitCommand(string agentId, string vendor);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SendInput dropped: agent {AgentId} was already claimed by the reviewer reaper and is being stopped — the round's dispatch fails here and the server heals it on resubmit")]
    partial void LogSendInputReapClaimed(string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SendInput dropped: agent {AgentId} was claimed by the reviewer reaper's unfenced absolute-lifetime path AFTER this delivery had already entered the section — the late re-read caught a healthy in-flight delivery racing a claim that landed mid-flight; the round's dispatch fails here and the server heals it on resubmit")]
    partial void LogSendInputReapClaimedLate(string agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reap of review-flow reviewer {AgentId} ({Reason}) aborted at the claim: {Cause}")]
    partial void LogReapAborted(string agentId, string reason, string cause);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reap of review-flow reviewer {AgentId} ({Reason}) aborted at the claim: activity advanced from generation {SelectedGeneration} to {CurrentGeneration} since it was selected")]
    partial void LogReapAbortedOnActivity(string agentId, string reason, ulong selectedGeneration, ulong currentGeneration);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Reap of review-flow reviewer {AgentId} ({Reason}) aborted at the claim: another claim got there first")]
    partial void LogReapAlreadyClaimed(string agentId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reaping review-flow reviewer {AgentId} ({Reason}) without the per-agent delivery section: a delivery held it for more than {WaitSeconds:F0}s, and the absolute lifetime cap is not deferrable by an in-flight (possibly permanently parked) write")]
    partial void LogUnsectionedReapClaim(string agentId, string reason, double waitSeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reaping review-flow reviewer {AgentId} ({Reason}) failed")]
    partial void LogReapFailed(Exception ex, string agentId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Parked resumable review-flow reviewer {AgentId} (canonical session {CanonicalSessionId}): slot freed, Codex thread kept alive for resume; hosted session-end suppressed")]
    partial void LogReviewerParked(string agentId, string canonicalSessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Park of review-flow reviewer {AgentId} was REJECTED by the server — ending it on the normal path instead of parking")]
    partial void LogReviewerParkRejected(string agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Park of review-flow reviewer {AgentId} got no definite reply (ambiguous) — leaving it intact for the next sweep to retry")]
    partial void LogReviewerParkAmbiguous(string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Parking review-flow reviewer {AgentId} ({Reason}) failed")]
    partial void LogParkFailed(Exception ex, string agentId, string reason);

    // Codex (PTY) turn-start diagnostic — after SendInput is delivered, did Codex act?
    [LoggerMessage(Level = LogLevel.Information, Message = "Codex turn started for agent {AgentId} after input ({ElapsedMs}ms after delivery)")]
    partial void LogCodexTurnStarted(string agentId, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Codex produced NO turn for agent {AgentId} within {Seconds}s of input delivery — the reviewer received the prompt but did not act on it")]
    partial void LogCodexTurnNotObserved(string agentId, double seconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Codex turn started for agent {AgentId} after one more submit ({ElapsedMs}ms after delivery)")]
    partial void LogCodexTurnStartedAfterResubmit(string agentId, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Codex started no turn for review-flow agent {AgentId} within {Seconds}s of delivery, one more submit included (written: {ResubmitWritten}); ending it so the flow fails the round")]
    partial void LogCodexRoundNotStarted(string agentId, double seconds, bool resubmitWritten);

    [LoggerMessage(Level = LogLevel.Information, Message = "Codex turn observer: could not resolve a rollout for agent {AgentId} — skipping turn-start diagnostic for this round")]
    partial void LogCodexTurnRolloutUnresolved(string agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Codex turn observer: rollout for agent {AgentId} became unreadable during observation — no turn verdict for this round (measurement gap, not evidence of no turn)")]
    partial void LogCodexTurnRolloutUnavailable(string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Codex turn observer faulted for agent {AgentId} (diagnostic only — delivery unaffected)")]
    partial void LogCodexTurnObserveFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SendSpecialKey '{Key}' dropped: agent {AgentId} not found on this daemon ({KnownAgents} agents registered)")]
    partial void LogSendSpecialKeyUnknownAgent(string agentId, string key, int knownAgents);

    [LoggerMessage(Level = LogLevel.Debug, Message = "SendRawInput dropped: agent {AgentId} not found on this daemon ({KnownAgents} agents registered)")]
    partial void LogSendRawInputUnknownAgent(string agentId, int knownAgents);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SendRawInput dropped: payload for agent {AgentId} (dispatch {DispatchId}) is not valid base64")]
    partial void LogSendRawInputUndecodable(string agentId, Guid dispatchId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "SendRawInput dropped: agent {AgentId} runtime '{Vendor}' has no raw-input surface")]
    partial void LogSendRawInputNotSupported(string agentId, string vendor);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Error reading output for agent {AgentId}")]
    partial void LogOutputReadError(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stopping the terminal mirror for agent {AgentId} failed")]
    partial void LogCloudSinkStopFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} failed during startup (exit code {ExitCode}): {Reason}")]
    partial void LogStartupFailed(string agentId, int? exitCode, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to report launch-window reap verdict for agent {AgentId} (continuing teardown)")]
    partial void LogVerdictReportFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Agent {AgentId} wedged on an unattended consent/trust dialog — failing the launch fast: {Reason}")]
    partial void LogConsentDialogWedge(string agentId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Captured failed-launch terminal tail for agent {AgentId} at {Path}")]
    partial void LogFailedLaunchCaptured(string agentId, string path);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to re-register agent {AgentId}")]
    partial void LogReRegisterFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Server refused the registration of agent {AgentId} ({Reason})")]
    partial void LogRegistrationRefused(string agentId, string? reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Server refused the re-registration of agent {AgentId} for this connection ({Reason}); it stays reported")]
    partial void LogReRegistrationRefusedForConnection(string agentId, string? reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Server refused the registration of agent {AgentId} for this connection ({Reason}); it stays reported, and its run starts once a registration is taken")]
    partial void LogRegistrationRefusedForConnection(string agentId, string? reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Work that waited for the registration of agent {AgentId} failed")]
    partial void LogRegisteredWorkFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to send terminal dimensions for agent {AgentId} (read-only viewers may render garbled until the next reconnect)")]
    partial void LogTerminalDimsSendFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Terminal dimensions for agent {AgentId} not sent: the daemon is shutting down")]
    partial void LogTerminalDimsSendCancelled(string agentId);

    void ReportDimsSendFailed(Exception ex, string agentId) {
        if (IsShutdownCancellation(ex, _shutdownCts.IsCancellationRequested)) LogTerminalDimsSendCancelled(agentId);
        else LogTerminalDimsSendFailed(ex, agentId);
    }

    /// <summary>A send the shutdown cancelled is expected, so it is not reported as a failure. A cancellation
    /// while the daemon runs on is one.</summary>
    internal static bool IsShutdownCancellation(Exception ex, bool shuttingDown) => shuttingDown && ex is OperationCanceledException;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} stuck in Starting for {Seconds:F1}s with no output (PID={Pid}, exited={Exited}), terminating")]
    partial void LogAgentStuck(string agentId, double seconds, int pid, bool exited);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Error {Step} for agent {AgentId}")]
    partial void LogCleanupStepFailed(Exception ex, string step, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Kept the worktree of agent {AgentId} at {Path} (branch {Branch}): it holds {Reason}. Remove it with `git worktree remove` once the work is saved")]
    partial void LogWorktreeKept(string agentId, string path, string branch, string reason);

    /// <summary>True when the worktree is gone, false when it holds work and stays.</summary>
    async Task<bool> RemoveOwnedWorktreeAsync(WorktreeInfo worktree, string agentId) {
        var removal = await WorktreeManager.RemoveAsync(worktree, _time);

        if (removal.KeptBecause is { } reason) {
            if (removal.TreeRemoved) LogCleanupStoppedAfterRemoval(agentId, worktree.Path, worktree.Branch, reason);
            else LogWorktreeKept(agentId, worktree.Path, worktree.Branch, reason);
        }

        return removal.TreeRemoved;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Removed the worktree of agent {AgentId} at {Path} but stopped the rest of its cleanup (branch {Branch}): {Reason}")]
    partial void LogCleanupStoppedAfterRemoval(string agentId, string path, string branch, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Agent {AgentId} did not exit after a stop; reporting it Failed rather than Completed")]
    partial void LogStopUnconfirmed(string agentId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Failed to report resolved model for agent {AgentId} (continuing)")]
    partial void LogReportResolvedModelFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Failed to report slash commands for agent {AgentId} (continuing)")]
    partial void LogReportCommandsFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "claude command probe: {Message}")]
    partial void LogClaudeCommandProbe(string message);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to launch agent {AgentId}")]
    partial void LogLaunchFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Error during cleanup of agent {AgentId}")]
    partial void LogCleanupError(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Error stopping agent {AgentId}")]
    partial void LogStopError(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} was stopped while still launching; terminating it without a graceful exit")]
    partial void LogStoppedWhileLaunching(string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Graceful /exit failed for agent {AgentId}; falling back to SIGTERM")]
    partial void LogGracefulExitFailed(Exception ex, string agentId);

    // The vendor is a parameter, not the literal "claude": this path stops EVERY hosted vendor, and
    // naming the wrong CLI in a stop diagnostic misdirects whoever is reading the daemon log to work
    // out which reviewer failed to exit.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Graceful /exit window of {Seconds}s elapsed for agent {AgentId} without {Vendor} exiting; falling back to SIGTERM")]
    partial void LogGracefulExitTimedOut(string agentId, double seconds, string vendor);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to end session for agent {AgentId} (server may not record SessionEnded)")]
    partial void LogEndSessionFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to register local agent {AgentId} with the server (continuing; terminal stays usable)")]
    partial void LogLocalRegisterFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "EndAgentSession for agent {AgentId} did not complete within {Seconds}s; proceeding with cleanup while the retry continues in the background (server reconciles on daemon disconnect)")]
    partial void LogEndSessionTimedOut(string agentId, double seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "DaemonStatusReport send did not complete within {Seconds}s; releasing the ordering gate (invocation already issued, so wire order still holds)")]
    partial void LogStatusReportSendTimedOut(double seconds);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Abandoned DaemonStatusReport send faulted after the ordering gate was released — ignoring")]
    partial void LogStatusReportSendFailedInBackground(Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Spawned what's-done generator for session {SessionId} (PID {Pid})")]
    partial void LogWhatsDoneSpawned(string sessionId, int pid);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to spawn what's-done generator for session {SessionId}")]
    partial void LogWhatsDoneSpawnFailed(Exception? ex, string sessionId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Failed to persist repo path for agent {AgentId}")]
    partial void LogRepoPathPersistFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "ACP bind/forwarder setup failed for agent {AgentId} — proceeding with no live transcript for this session")]
    partial void LogAcpBindFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The server records nothing of the ACP session agent {AgentId} reopened; its first turn stays held")]
    partial void LogReopenedTranscriptRefused(string agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "ACP bind for agent {AgentId} resolved after the agent had already finalized — aborting setup without registering a binding")]
    partial void LogAcpBindAbortedAgentGone(string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "ACP transcript forwarder faulted for agent {AgentId}")]
    partial void LogAcpForwarderFaulted(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Source claim for agent {AgentId} failed — tearing the launch down (the session cannot be envelope-stamped)")]
    partial void LogAcpSourceClaimFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Source claim for agent {AgentId} was rejected by the server — tearing the launch down")]
    partial void LogAcpSourceClaimRejected(string agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Confirm loop for agent {AgentId} stopped without confirming (outcome {Outcome}) — the server's recovery owns the provisional row")]
    partial void LogConfirmSessionLaunchStopped(string agentId, string outcome);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Confirm for agent {AgentId} did not land — retrying (a confirm failure never tears the agent down)")]
    partial void LogConfirmSessionLaunchRetrying(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "ACP final transcript drain for agent {AgentId} exceeded its {Seconds}s budget — proceeding to end the session; any undrained transcript is lost")]
    partial void LogAcpFinalDrainTimedOut(string agentId, double seconds);

    // The transcript scan is the only place agent.SessionId is ever assigned — the vendor's own
    // session-start hook posts to the SERVER, not here — so none of these three may describe it as a
    // fallback behind some other link.
    [LoggerMessage(Level = LogLevel.Information, Message = "Terminating {Count} agent(s) for daemon shutdown; reporting them ended within {Seconds:F0}s")]
    partial void LogShutdownReportStarted(int count, double seconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} reported ended for daemon shutdown")]
    partial void LogShutdownReported(string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shutdown report budget expired at agent {AgentId}; the rest of this daemon's agents end only as far as the server infers from the transport drop")]
    partial void LogShutdownReportBudgetExpired(string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to report agent {AgentId} ended for daemon shutdown")]
    partial void LogShutdownReportFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} linked to session {SessionId} by matching its transcript file")]
    partial void LogSessionIdDetected(string agentId, string sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Transcript-based session-id detection failed for agent {AgentId}; nothing else assigns one, so this agent stays unlinked")]
    partial void LogSessionIdDetectFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} still has no transcript {Seconds:F0}s after spawn; the surface is showing 'waiting for session to start'. Detection continues while the agent is running.")]
    partial void LogSessionIdSlow(string agentId, double seconds);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Agent {AgentId} passed over rollout {Rollout}: its first message does not open with the agent's launch prompt")]
    partial void LogOpeningPassedOver(string agentId, string rollout);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} has not linked its session, and {Count} rollout(s) in its shared tree were passed over because their first message does not open with its launch prompt. If one is its own, the text Codex was started with no longer begins with that prompt, and the agent never links")]
    partial void LogOpeningNeverMatched(string agentId, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} has exited (code {ExitCode}) though its output had not ended; ending its run")]
    partial void LogExitFoundByLivenessCheck(string agentId, int? exitCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} found transcript of session {Found}, not its own session {Own}; not linking it")]
    partial void LogForeignTranscriptSkipped(string agentId, string found, string own);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} runs in place with no known session id; its transcript is not discovered, since another session in the same folder would match")]
    partial void LogSessionIdUndiscoverable(string agentId);

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]|\x1B\].*?\x07|\x1B[()][AB012]|\x1B\[[\?]?[0-9;]*[hlm]")]
    private static partial Regex StripAnsiRegex();

    /// <summary>
    /// Method exposed for unit tests so they can drive <see cref="HandleLaunchAgent"/>
    /// without going through SignalR. Keeps the private handler private to everyone else.
    ///
    /// <para>A launch executes on the serial lane, not the caller's stack, so this seam also waits for the
    /// lane to go quiescent and for an in-place resume's readiness verdict, which is judged off the lane —
    /// every caller asserts on the launch's side effects immediately after it returns. Use
    /// <see cref="SubmitLaunchAgentForTest"/> when the point of the test is that the handler returns
    /// WITHOUT execution (a consent-parked launch would never drain).</para>
    /// </summary>
    internal async Task HandleLaunchAgentForTest(LaunchAgentCommand cmd) {
        await HandleLaunchAgent(cmd);
        await DrainLaneForTest();
        await ReadinessJudgedForTest();
    }

    /// <summary>Test-only: drive the launch handler and return the moment IT returns — no waiting for
    /// the lane. This is the seam for the unparking pins.</summary>
    internal Task SubmitLaunchAgentForTest(LaunchAgentCommand cmd) => HandleLaunchAgent(cmd);

    /// <summary>Test-only: completes once the execution lane has nothing queued or in flight (or
    /// immediately when no processor is published).</summary>
    internal Task DrainLaneForTest() => Processor?.WhenIdleForTest() ?? Task.CompletedTask;

    /// <summary>Test-only: publish the sequenced processor after construction — the pair to the
    /// <c>deferProcessorPublication</c> constructor flag, so a test can observe the transition barrier that
    /// production never exercises (publication there precedes handler wiring).</summary>
    internal void PublishSequencedProcessorForTest() => PublishSequencedProcessor();

    /// <summary>Test-only: the published processor, so a test can assert on the lane's own tracking
    /// state (active launch instances, queued-stop depth, coalescing keys).</summary>
    internal SequencedCommandProcessor? ProcessorForTest => Processor;

    /// <summary>Test-only: the un-sequenced stop-admission probe, so a test can pin what admission
    /// actually considers a target.</summary>
    internal bool IsKnownStopTargetForTest(string agentId) => IsKnownStopTarget(agentId);

    /// <summary>Test-only: drive the per-agent PTY read loop directly (mirrors the fire-and-forget
    /// <c>_ = ReadAgentOutputAsync(agent)</c> in HandleLaunchAgent) so a seeded agent's consent-dialog
    /// fail-fast + tail-capture can be exercised without the full ReviewFlow launch gauntlet.</summary>
    internal Task ReadAgentOutputForTest(AgentInstance agent) => ReadAgentOutputAsync(agent);

    /// <summary>Test-only: drive the read loop's finally-block teardown directly (mirrors what
    /// <c>ReadAgentOutputAsync</c>'s own finally invokes) so the verdict-report arm, its ordering
    /// against the process-exit wait, and the rest of teardown can be exercised without needing a
    /// runtime whose <c>ReadOutputAsync</c> stream can be driven to completion.</summary>
    internal Task FinalizeAgentRunForTest(AgentInstance agent) => FinalizeAgentRunAsync(agent);

    /// <summary>Test-only: the retained failed-launch log root, for asserting a capture landed.</summary>
    internal FailedLaunchLog? FailedLaunchLogForTest => _failedLaunchLog;

    /// <summary>Test-only: register a pre-built agent so cleanup/lifecycle can be driven directly.</summary>
    internal void RegisterAgentForTest(AgentInstance agent) => PublishAgent(agent);

    /// <summary>Test-only: look up a tracked agent by id (null if absent), so a launch test can
    /// assert the resolved <see cref="AgentInstance.Work"/> / <see cref="AgentInstance.Worktree"/>.</summary>
    internal AgentInstance? GetAgentForTest(string agentId) => _agents.GetValueOrDefault(agentId);

    /// <summary>Test-only entry point to the private cleanup path.</summary>
    internal Task CleanupAgentForTest(string agentId) => CleanupAgentAsync(agentId);

    /// <summary>Drive one quarantine-retry sweep (drains confirmed-dead
    /// entries and deletes their durable records) so a test needn't wait for a heartbeat tick.</summary>
    internal Task RetryQuarantineForTest() => RetryQuarantineOnceAsync(_shutdownCts.Token);

    /// <summary>Test-only: number of agents currently tracked (for awaiting cleanup).</summary>
    internal int ActiveAgentCountForTest => _agents.Count;

    /// <summary>Test-only entry point to the shared stop EXECUTOR — the ungated path internal reaping and
    /// local-socket stops use, which deliberately bypasses the execution lane.</summary>
    internal Task HandleStopAgentForTest(string agentId) => HandleStopAgent(agentId);

    /// <summary>Test-only entry point mirroring the <c>StopAgent</c> hub wiring — i.e. the UN-SEQUENCED
    /// stop COMMAND, which is committed to the execution lane, unlike <see cref="HandleStopAgentForTest"/>
    /// above. Waits for the lane to drain, so a caller can assert on the stop's side effects.</summary>
    internal async Task HandleServerStopAgentForTest(string agentId) {
        await HandleUnsequencedStopAgent(agentId);
        await DrainLaneForTest();
    }

    internal async Task HandleStopAgentKeepingSessionForTest(StopAgentKeepingSessionCommand cmd) {
        await HandleStopAgentKeepingSession(cmd);
        await DrainLaneForTest();
    }

    /// <summary>Test-only: commit an un-sequenced stop and return the moment the handler returns — no
    /// waiting for the lane.</summary>
    internal Task SubmitServerStopAgentForTest(string agentId) => HandleUnsequencedStopAgent(agentId);

    /// <summary>Test-only entry point to the sequenced
    /// stop handler so a heal-barrier test can drive a Seq'd <see cref="StopAgentV2"/> through the
    /// processor's serial lane (advances the watermark; the confirmed-dead id then falls out of both
    /// LiveAgents and Quarantined). Waits for the lane to drain, since the handler itself does not
    /// await execution.</summary>
    internal async Task HandleStopAgentV2ForTest(StopAgentV2 cmd) {
        await HandleStopAgentV2(cmd);
        await DrainLaneForTest();
    }

    /// <summary>Test-only: submit a sequenced stop and return the moment the handler returns — no
    /// waiting for the lane, so a test can pin that ACCEPTANCE is answered while EXECUTION queues.</summary>
    internal Task SubmitStopAgentV2ForTest(StopAgentV2 cmd) => HandleStopAgentV2(cmd);

    /// <summary>Test-only entry point to the private send-input handler (bracketed-paste submit).</summary>
    internal Task HandleSendInputForTest(SendInputCommand cmd) => HandleSendInput(cmd);

    internal Task HandleCompactAgentForTest(CompactAgentCommand cmd) => HandleCompactAgent(cmd);

    internal Task HandleSendRawInputForTest(SendRawInputCommand cmd) => HandleSendRawInput(cmd);

    internal Task HandleSendSpecialKeyForTest(string agentId, string key) => HandleSendSpecialKey(agentId, key);

    /// <summary>Test-only: run ONE selected reap exactly as the heartbeat does (claim, then stop only
    /// if the claim was won) — the seam for driving a candidate selected before some racing event.</summary>
    internal Task ReapReviewerForTest(ReapCandidate candidate) => ReapReviewerAsync(candidate);

    /// <summary>Test-only: run ONE selected PARK exactly as the heartbeat does (claim, report, then the
    /// ack-gated teardown) — the seam for driving the arm-A park state machine against a fake
    /// <see cref="ServerConnection"/> whose <see cref="ServerConnection.ReportParticipantParkedAsync"/>
    /// returns a chosen <see cref="ParkAck"/>.</summary>
    internal Task ParkReviewerForTest(ReapCandidate candidate) => ParkReviewerAsync(candidate, _shutdownCts.Token);

    /// <summary>Test-only: the claim ALONE, without the teardown it gates. Lets a contention test pin
    /// which side won the section without also driving a stop whose (slow, side-effecting) teardown is
    /// not what is under test.</summary>
    internal Task<bool> TryClaimReapForTest(ReapCandidate candidate) => TryClaimReapAsync(candidate, _shutdownCts.Token);

    /// <summary>Test-only: the post-claim stop ALONE, without a real claim ahead of it — lets a test
    /// swap <c>_agents</c>' entry for <c>candidate</c>'s id between "claim won" and this call to prove
    /// the incarnation re-check aborts rather than stopping a relaunch.</summary>
    internal Task StopClaimedReapForTest(ReapCandidate candidate) => StopClaimedReapAsync(candidate);

    /// <summary>Test-only entry point to the private probe-borrow-source handler.</summary>
    internal Task<BorrowProbeResult> HandleProbeBorrowSourceForTest(string path) => HandleProbeBorrowSource(path);

    /// <summary>Test-only entry point to the private reviewer-model preflight handler.</summary>
    internal ReviewerModelResolveResponseV1 HandleResolveReviewerModelForTest(ReviewerModelResolveRequestV1 req) =>
        HandleResolveReviewerModel(req);

    /// <summary>Test-only entry point to the pure explicit-model resolved-report builder.</summary>
    internal static ExplicitReviewerModelResolvedV1? BuildExplicitReviewerModelReportForTest(
            string agentId, string vendor, ExplicitReviewerModelLaunch block, IReviewerModelResolver? resolver) =>
        BuildExplicitReviewerModelReport(agentId, vendor, block, resolver);

    internal Task<AgentRegisteredResponse> RegisterAgentForTestAsync(AgentInstance agent) => RegisterAgentAsync(agent);
    internal Task ReRegisterAgentsForTestAsync() => ReRegisterAgentsAsync();
    internal void ReportCommandsForTest(string agentId, IReadOnlyList<HostedAgentCommand> commands) => ReportCommands(agentId, commands);
    internal void HandleResizeTerminalForTest(ResizeTerminalCommand cmd) => _ = HandleResizeTerminal(cmd);
    internal LocalPermissionBridge PermissionBridgeForTest => _permissionBridge;
}

/// <summary>
/// Stand-in <see cref="IPtyProcess"/> for failed-launch cleanup paths where we
/// need an <see cref="AgentInstance"/> to satisfy <c>launcher.Cleanup</c> but no
/// live PTY ever existed. All members are no-ops; the launcher only reads
/// <see cref="AgentInstance.Worktree"/> and <see cref="AgentInstance.McpConfigPath"/>.
/// </summary>
internal sealed class NoopPtyProcess : IPtyProcess {
    public static readonly NoopPtyProcess Instance = new();
    NoopPtyProcess() { }

    public int  Pid       => 0;
    public bool HasExited => true;
    public int? ExitCode  => 0;

    public ValueTask DisposeAsync() => default;

    public Task WaitForExitAsync(TimeSpan? timeout = null) => Task.CompletedTask;
    public Task TerminateAsync(TimeSpan?   timeout = null) => Task.CompletedTask;

#pragma warning disable CS1998
    public async IAsyncEnumerable<byte[]> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default) {
        yield break;
    }
#pragma warning restore CS1998

    public Task WriteAsync(string input) => Task.CompletedTask;
    public Task WriteAsync(byte[] data) => Task.CompletedTask;
    public void Resize(ushort     cols, ushort rows) { }
    public void SendInterrupt() { }
}
