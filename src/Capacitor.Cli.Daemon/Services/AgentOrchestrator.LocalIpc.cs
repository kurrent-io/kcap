using Capacitor.Cli.Sqlite.History;
using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.Harness.Cursor;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Resume;
using Capacitor.Cli.Daemon.Harness.Claude;
using Capacitor.Cli.Daemon.Harness.Cursor;
using Capacitor.Cli.Recording.History;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Services;

/// Local-socket entry points invoked by <see cref="LocalControlServer"/>.
internal partial class AgentOrchestrator {
    /// <summary>Reply to a <c>kcap agent ls</c> request with a tab-separated agent table. The state
    /// column also lists the ledger entries that have no live agent.</summary>
    public Task HandleLocalListAsync(bool withTitles, bool withState, Stream stream, CancellationToken ct) {
        withTitles |= withState;

        var lines = _agents.Values.Select(a => ListRow(
            a.Id, a.ShownStatus, a.RepoPath, KindText(a.Kind), a.FlowRunId, a.FlowRole, withTitles ? a.ResolvedTitle ?? a.Title : null,
            withState ? (_resumeCandidates.ContainsKey(a.Id) ? "resuming" : "running") : null));

        if (withState) {
            lines = lines.Concat(LedgerOnlyAgents().Select(l => ListRow(
                l.Entry.AgentId, l.Status, l.Entry.Launch.RepoPath, KindText(l.Entry.Participant?.Kind ?? LaunchKind.Default), l.Entry.Launch.FlowRunId,
                l.Entry.Launch.FlowRole, l.Entry.Launch.Title, l.State)));
        }

        lines = lines.Concat((_attachments?.Live ?? []).Select(a => ListRow(
            a.AgentId, "Running", null, AttachedKind, null, null, null, withState ? AttachedKind : null)));

        return FrameCodec.WriteAsync(stream, new LocalFrame(FrameType.AgentList) { Text = string.Join('\n', lines.ToList()) }, ct);

        string ListRow(string id, string status, string? repo, string kind, string? flowRunId, string? flowRole, string? title, string? state) =>
            $"{id}\t{status}\t{Cell(repo)}\t{kind}\t{Cell(flowRunId)}\t{Cell(flowRole)}"
            + (withTitles ? $"\t{Cell(title)}" : "")
            + (state is null ? "" : $"\t{Cell(state)}");
    }

    /// <summary>
    /// Neutralises the table's own delimiters in a free-form field. A repo path may legally
    /// contain a tab or newline, which would shift the reader's columns or split the row — and the
    /// CLI keys `stop --all`'s confirmation off the kind column, so a shifted row understates the
    /// blast radius the user is agreeing to.
    /// </summary>
    static string Cell(string? value) =>
        value is null ? "" : value.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');

    /// Wire spelling of <see cref="LaunchKind"/>. Kept separate from the enum name so the table
    /// reads as a CLI column rather than a .NET identifier. A future kind that falls through the
    /// switch reports its own enum name rather than masquerading as "agent" — the CLI's
    /// `IsProtectedKind` then fails safe (protected) on anything it doesn't recognise, instead of
    /// the daemon advertising an unprotected kind that its own `Kind != Default` checks would
    /// still protect.
    static string KindText(LaunchKind kind) => kind switch {
        LaunchKind.Default    => "agent",
        LaunchKind.Review     => "review",
        LaunchKind.ReviewFlow => "review-flow",
        _                     => kind.ToString(),
    };

    /// <summary>The kind of a terminal session steered through its mod, which this daemon does not host. A client that
    /// does not know it reads it as protected, as it does any kind but <c>agent</c>.</summary>
    internal const string AttachedKind = "attached";

    /// <summary>
    /// The supervision payload's agent rows: every entry in _agents (all statuses — same
    /// visibility as `kcap agent ls`; quarantined-but-removed children are gone from _agents
    /// already). Order is a wire contract: created_at ascending, id-ordinal tie-break —
    /// ConcurrentDictionary enumeration order must never leak into the payload.
    /// </summary>
    /// Launches still in their runtime handshake, so a client can show an agent the daemon has
    /// not published yet. One the publish has overtaken is left out: the published row is the
    /// authoritative one and a client must never list an id twice.
    internal List<PendingLaunchDto> SnapshotPendingForStatus() =>
        [.. _pendingLaunches.Values
            .Where(p => !_agents.ContainsKey(p.Id))
            .OrderBy(p => p.CreatedAt)
            .ThenBy(p => p.Id, StringComparer.Ordinal)
            .Select(p => new PendingLaunchDto(
                p.Id, p.Vendor ?? "", p.RepoPath, p.Title, p.CreatedAt, p.ActivityClock.LaunchStage, KindText(p.Kind), p.KcapSessionId))];

    /// <summary>Whether any agent is running or starting, as one observation: an admitted launch still before its
    /// runtime starts (consent, worktree, attachments), a pending one, or a published one. A launch is admitted before
    /// it is pending and leaves admission only after it is published, so reading the admissions under the lock misses
    /// none. A launch still queued has not been admitted; it is no different from one that arrives after this.</summary>
    internal bool BusyForStatus() {
        lock (_membership) {
            return _admission.InFlight > 0
                || !_pendingLaunches.IsEmpty
                || _agents.Values.Any(a => a.Status is "Starting" or "Running");
        }
    }

    /// <summary>The live agents, then the ledger entries with no live agent. The ledger is read whole, before
    /// the live agents, and reconciled against that one live observation, so an agent that is published or
    /// cleaned up in between is listed once rather than in neither part.</summary>
    internal List<AgentStatusDto> SnapshotAgentsForStatus() {
        var ledger = LedgerOnlyAgents(includeLive: true);
        var live   = LiveStatusRows();
        var listed = live.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);

        return [
            .. live, .. ledger.Where(l => !listed.Contains(l.Entry.AgentId)).Select(l => LedgerStatusRow(l.Entry, l.Status)),
            .. (_attachments?.Live ?? []).Select(a => AttachedStatusRow(a, _attachments!.RuntimeOf(a.AgentId)?.AwaitingInput))
        ];
    }

    /// <summary>No repository, worktree or terminal: the daemon knows the session and nothing it would host.</summary>
    static AgentStatusDto AttachedStatusRow(ModAttachmentRecord attached, bool? awaitingInput) => new(
        attached.AgentId, AttachedKind, "claude", null, "Running", null, null, null, attached.AttachedAt.UtcDateTime, null, null,
        HasTerminal: false, SessionId: SessionIds.Canonical(attached.SessionId), AwaitingInput: awaitingInput,
        TranscriptFormat: TranscriptFormats.Vendor);

    /// <summary>The session the server files the agent under: the one it was launched or resumed into, else
    /// the ACP session its runtime opened. Null until the agent has one.</summary>
    static string? SessionOf(AgentInstance agent) =>
        agent.SessionId ?? SessionIds.Canonical((agent.Runtime as IAcpTranscriptSource)?.AcpSessionId);

    /// <summary>How long a session query waits for a launching agent's session to be bound on the server.
    /// An ACP agent's first turn is queued before the agent is published and bound, so its first tool
    /// call can arrive inside that window.</summary>
    internal static readonly TimeSpan AgentSessionBindWait = TimeSpan.FromSeconds(10);

    static readonly TimeSpan AgentSessionBindPoll = TimeSpan.FromMilliseconds(100);

    /// <summary>Answers a hosted agent's own kcap MCP servers, which start before the agent's session
    /// exists and so cannot be handed it in their environment. An empty reply means no such agent, or no
    /// session the server holds yet; the caller asks again on its next call.</summary>
    public async Task HandleLocalAgentSessionAsync(string agentId, Stream stream, CancellationToken ct) {
        var started = _time.GetTimestamp();
        while (!AgentSessionSettled(agentId) && _time.GetElapsedTime(started) < AgentSessionBindWait)
            await Task.Delay(AgentSessionBindPoll, _time, ct);

        await FrameCodec.WriteAsync(stream, LocalFrame.AgentSessionReply(HeldSessionOf(agentId)), ct);
    }

    public Task HandleLocalAgentCommandsAsync(string agentId, Stream stream, CancellationToken ct) {
        HostedAgentCommand[] commands = _agents.TryGetValue(agentId, out var agent) && agent.Commands is { } known ? [.. known] : [];
        var json = JsonSerializer.Serialize(commands, AgentCommandsIpcJsonContext.Default.HostedAgentCommandArray);

        return FrameCodec.WriteAsync(stream, LocalFrame.AgentCommandsReply(json), ct);
    }

    /// <summary>Streams the message the agent is writing until its runtime ends or the client hangs up. An
    /// agent this daemon does not host, or whose runtime sees no message before it is finished, ends at once.</summary>
    public async Task HandleLocalLiveReplyWatchAsync(string agentId, Stream stream, CancellationToken ct) {
        if (!_agents.TryGetValue(agentId, out var agent) || agent.Runtime.LiveReplies is not { } replies) return;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Without this a client that hung up would hold its watch until the agent's next piece.
        _ = Task.Run(async () => {
            try { while (await FrameCodec.ReadAsync(stream, cts.Token) is not null) { } }
            catch { /* ignored */ }
            try { await cts.CancelAsync(); } catch (ObjectDisposedException) { }
        }, cts.Token);

        try {
            await foreach (var reply in replies.WatchAsync(cts.Token))
                await FrameCodec.WriteAsync(stream, FrameCodec.LiveReplyFrame(reply), cts.Token);
        } catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Net.Sockets.SocketException) {
            // the client hung up, or the daemon is stopping
        }
    }

    /// <summary>The agent's session once the server holds it. A transcript's session is held only once its
    /// bind succeeded: answering it before, or after a failed bind, would have the caller keep an id the
    /// server refuses for good.</summary>
    string? HeldSessionOf(string agentId) =>
        _agents.TryGetValue(agentId, out var agent)
     && (agent.Runtime is not IAcpTranscriptSource || agent.TranscriptBound is true)
            ? SessionOf(agent)
            : null;

    /// <summary>False while the agent is still launching, or its transcript's bind is still in flight.</summary>
    bool AgentSessionSettled(string agentId) =>
        _agents.TryGetValue(agentId, out var agent)
            ? agent.Runtime is not IAcpTranscriptSource || agent.TranscriptBound is not null
              || agent.Status is not ("Starting" or "Running")
            : !_pendingLaunches.ContainsKey(agentId);

    internal static string TranscriptFormatOf(AgentInstance agent) =>
        agent.Runtime is IAcpTranscriptSource ? TranscriptFormats.Envelopes : TranscriptFormats.Vendor;

    List<AgentStatusDto> LiveStatusRows() =>
        [.. _agents.Values
            .OrderBy(a => a.CreatedAt)
            .ThenBy(a => a.Id, StringComparer.Ordinal)
            .Select(a => new AgentStatusDto(
                a.Id, KindText(a.Kind), a.Vendor, a.Checkout.Repository, a.ShownStatus,
                a.FlowRunId, a.FlowRole, a.RequesterUserId, a.CreatedAt,
                // Local spawns store "" for "no model" (HandleLocalSpawnAsync's LauncherContext),
                // and a server-driven launch with a blank requested model can retain "" too
                // (ModelSelectionLaunchPolicy.Evaluate treats blank as Honor, i.e. pass-through
                // unchanged) — but the wire contract pins absent = null. Normalize here, at the
                // wire boundary, rather than changing what AgentInstance stores.
                string.IsNullOrWhiteSpace(a.Model) ? null : a.Model, a.RequesterDisplay,
                HasTerminal: a.Runtime.EmitsTerminalOutput, Title: a.ResolvedTitle ?? a.Title, TranscriptPath: a.TranscriptPath,
                WorktreePath: a.Checkout.Worktree,
                WorkLocation: a.Checkout.BorrowedFrom is null ? WorkLocationText.Owned : WorkLocationText.Borrowed,
                BorrowedFrom: a.Checkout.BorrowedFrom,
                SessionId: SessionOf(a),
                Branch: string.IsNullOrWhiteSpace(a.Worktree.Branch) ? null : a.Worktree.Branch,
                // Only a live agent can wait on the user; a terminal one keeps whatever its clock
                // last recorded, which must not read as a pending ask.
                AwaitingInput: a is { Status: "Running", ActivityClock.AwaitingInput: true },
                TranscriptFormat: TranscriptFormatOf(a),
                // Null until the agent's first subagent report, a number from then on: the clock's
                // count only while the agent is live, since nothing runs under a terminal one.
                LiveSubagents: a.ActivityClock.LiveSubagents is { } live ? (a.Status == "Running" ? live : 0) : null,
                UsageLimit: a.Status == "Running" ? a.UsageLimit : null,
                TerminalDialog: a.Status == "Running" ? a.TerminalDialog : null,
                SignInRequired: a.Status == "Running" && a.SignInRequired,
                WorkingSince: a is { Status: "Running", ActivityClock.WorkingFor: { } working }
                    ? (_time.GetUtcNow() - working).UtcDateTime : null,
                AccountDirectory: a.Account?.Directory, AccountId: a.Account?.AccountId, AccountLabel: CurrentAccountLabel(a.Account?.AccountId, a.Account?.Label),
                TurnAttested: a is { Status: "Running", ActivityClock.TurnAttested: true },
                IsPrivate: a.IsPrivate,
                LaunchPromptUnconfirmed: a is { Status: "Running", Runtime.LaunchPromptUnconfirmed: true },
                KcapSessionId: a.KcapSessionId,
                NothingInFlight: a is { Status: "Running", ActivityClock.NothingInFlight: true }))];

    /// The checkout is resolved as the live agent's is, so a row keeps its rail group across the handoff.
    AgentStatusDto LedgerStatusRow(ResumeLedgerEntry entry, string status) {
        var worktree = ResumedWorktree(entry);
        var checkout = AgentCheckout.Resolve(worktree, entry.Launch.Work, borrowedSnapshotSource: null);

        return new(
            entry.AgentId, KindText(entry.Participant?.Kind ?? LaunchKind.Default), entry.Vendor, checkout.Repository, status,
            entry.Launch.FlowRunId, entry.Launch.FlowRole, entry.Launch.RequesterUserId, entry.CreatedAt.UtcDateTime,
            string.IsNullOrWhiteSpace(entry.Launch.Model) ? null : entry.Launch.Model, entry.Launch.RequesterDisplay,
            HasTerminal: entry.HasTerminal, Title: entry.Launch.Title, WorktreePath: checkout.Worktree,
            WorkLocation: checkout.BorrowedFrom is null ? WorkLocationText.Owned : WorkLocationText.Borrowed,
            BorrowedFrom: checkout.BorrowedFrom,
            SessionId: entry.SessionId,
            Branch: string.IsNullOrWhiteSpace(worktree.Branch) ? null : worktree.Branch,
            TranscriptFormat: entry.TranscriptFormat,
            TranscriptPath: entry.TranscriptPath,
            Interruption: entry.State == ResumeState.Interrupted ? entry.LastError : null,
            AccountDirectory: entry.Launch.AccountDirectory, AccountId: entry.Launch.AccountId, AccountLabel: CurrentAccountLabel(entry.Launch.AccountId, entry.Launch.AccountLabel),
            KcapSessionId: entry.KcapSessionId);
    }

    /// <summary>
    /// Serves the legacy <c>Stop</c> frame from older clients that predate --force. That frame
    /// has no force concept, so it always behaves as if --force were passed: an older client
    /// gets exactly its previous (unprotected) behaviour, and gains no new refusals it has no
    /// way to override.
    /// </summary>
    public Task HandleLocalStopAsync(string agentId, Stream stream, CancellationToken ct) =>
        HandleLocalStopCoreAsync(force: true, agentId, stream, ct, reportMissing: false);

    /// <summary>
    /// `kcap agent stop` with protection. A review or flow agent is refused unless the user
    /// passed --force; a stop-all reports them as `skipped` rather than silently omitting them.
    /// Calls the stop core directly rather than <c>HandleStopAgent</c>: the private-agent guard
    /// there defends against server-origin commands, and a request arriving on the daemon's own
    /// 0600 socket is the owner's. Stops run concurrently — each can take up to 25s (graceful
    /// wait plus terminate), so serial teardown would be unusable.
    /// </summary>
    public Task HandleLocalStopV2Async(bool force, string agentId, Stream stream, CancellationToken ct) =>
        HandleLocalStopCoreAsync(force, agentId, stream, ct, reportMissing: true);

    async Task HandleLocalStopCoreAsync(bool force, string agentId, Stream stream, CancellationToken ct, bool reportMissing) {
        if (agentId.Length == 0) {
            var all       = _agents.Values.ToList();
            var eligible  = all.Where(a => force || a.Kind == LaunchKind.Default).ToList();
            var results   = await Task.WhenAll(eligible.Select(StopAgentCoreAsync));
            var stopped   = eligible.Zip(results, (a, ok) => $"{a.Id}\t{StatusText(ok)}");

            // The exact negation of the eligible predicate above — not a set difference.
            // AgentInstance is a record with mutable fields (Status, LastOutputAt, ...), so
            // Except would hash teardown-mutable state while the eligible agents are still
            // draining from the WhenAll above, and could misreport a stopped agent as skipped too.
            var skipped = all.Where(a => !force && a.Kind != LaunchKind.Default).Select(a => $"{a.Id}\tskipped");

            // A participant still resuming has no agent yet, but the same protection.
            var resuming = PendingParticipantIds().Where(id => !_agents.ContainsKey(id)).ToList();
            var pending  = force
                ? await Task.WhenAll(resuming.Select(async id => $"{id}\t{StatusText(await WithdrawPendingAsync(id))}"))
                : [.. resuming.Select(id => $"{id}\tskipped")];

            // A steered terminal session is protected as any kind but a plain agent is.
            var attachedIds = _attachments?.Live.Select(a => a.AgentId).ToList() ?? [];
            var attached    = force && _attachments is { } steered
                ? attachedIds.Select(id => $"{id}\t{StatusText(steered.Stop(id))}").ToList()
                : [.. attachedIds.Select(id => $"{id}\tskipped")];

            await FrameCodec.WriteAsync(stream, LocalFrame.StopAck(string.Join('\n', stopped.Concat(skipped).Concat(pending).Concat(attached))), ct);

            return;
        }

        if (_attachments is { } attachments && attachments.Holds(agentId)) {
            await FrameCodec.WriteAsync(stream, LocalFrame.StopAck($"{agentId}\t{StatusText(attachments.Stop(agentId))}"), ct);

            return;
        }

        // Read before the live agent: a launch publishes its agent before it leaves this set, so one that
        // settles between the two reads is still found live.
        var starting = CancellableLaunchesFor(agentId);

        if (_agents.TryGetValue(agentId, out var agent)) {
            if (!force && agent.Kind != LaunchKind.Default) {
                // A flow participant going away mid-round strands the flow; a plain hosted
                // review has no round to strand, just a result that will never come back.
                var consequence = agent.Kind == LaunchKind.ReviewFlow
                    ? "Stopping it mid-round leaves the flow without a participant."
                    : "Stopping it discards the review before it can report back.";

                await FrameCodec.WriteAsync(stream, LocalFrame.Error(
                    $"{agentId} is a {ProtectionReason(agent)}. {consequence} Pass --force to stop it anyway."), ct);

                return;
            }

            if (await RefuseProtectedStartingAsync(force, agentId, starting, stream, ct)) return;

            // A launch under the same id would otherwise start under the id just stopped; the one that
            // published this agent may still be finishing, so the agent is stopped once they settle. One
            // that outlasts the wait stops the agent under this id itself when it settles.
            var ok = await SettleCancelledLaunchesAsync(starting)
                && (_agents.GetValueOrDefault(agentId) is not { } current || await StopAgentCoreAsync(current));
            await FrameCodec.WriteAsync(stream, LocalFrame.StopAck($"{agentId}\t{StatusText(ok)}"), ct);

            return;
        }

        // A launch queued or starting has no agent yet: cancel it, and answer once it has settled. Before
        // the resume discard below, which would otherwise remove a starting launch's worktree under it.
        if (await RefuseProtectedStartingAsync(force, agentId, starting, stream, ct)) return;

        if (starting.Length > 0) {
            var ok = await CancelStartingLaunchesAsync(agentId, starting);
            await FrameCodec.WriteAsync(stream, LocalFrame.StopAck($"{agentId}\t{StatusText(ok)}"), ct);

            return;
        }

        if (!force && TryReadLedger(agentId) is { Participant: { } participant } ledgered) {
            await FrameCodec.WriteAsync(stream, LocalFrame.Error(
                $"{agentId} is a {ProtectionReason(participant.Kind.ToString(), ledgered.Launch.FlowRunId, ledgered.Launch.FlowRole)}. "
              + "Stopping it mid-round leaves the flow without a participant. Pass --force to stop it anyway."), ct);

            return;
        }

        // Not live here — it may be a survivor of a previous daemon incarnation, which the PID
        // record can still reap. This is why the client sends full ids verbatim. The record
        // carries the same Kind/FlowRunId/FlowRole the live agent would have, so protection still
        // applies — a review-flow survivor from a prior incarnation is refused exactly like a
        // live one. StopByPidRecordAsync itself stays policy-free (it's shared with the
        // server-origin HandleStopAgent path); the decision is made here, before it ever runs.
        // An agent a restart left resuming or interrupted has no process, only its ledger entry.
        var discard   = DiscardResumeEntry(agentId);
        var discarded = discard.Discarded;

        if (discard.Live is { } late) {
            // Its resume published between the live check above and the discard.
            var ok = await StopAgentCoreAsync(late);
            await FrameCodec.WriteAsync(stream, LocalFrame.StopAck($"{agentId}\t{StatusText(ok)}"), ct);

            return;
        }

        // Only once no survivor of the agent can still be working in the worktree.
        Task ReleaseDiscardedAsync() =>
            discard is { LeavesResourcesToStop: true, Entry: { } entry } ? RemoveDiscardedResourcesAsync(entry) : Task.CompletedTask;

        if (_pidRecords is null || !_pidRecords.TryRead(agentId, out var found)) {
            await ReleaseDiscardedAsync();
            await FrameCodec.WriteAsync(stream, LocalFrame.StopAck($"{agentId}\t{StatusText(discarded)}"), ct);

            return;
        }

        if (found is not { } record) {
            await ReleaseDiscardedAsync();

            // A confirmed snapshot target may have finished while the owner read the prompt.
            await FrameCodec.WriteAsync(stream,
                discarded     ? LocalFrame.StopAck($"{agentId}\tstopped")
              : reportMissing ? LocalFrame.StopAck($"{agentId}\tmissing")
              :                 LocalFrame.NoSuchAgent(agentId), ct);

            return;
        }

        if (!force && record.Kind != nameof(LaunchKind.Default)) {
            var consequence = record.Kind == nameof(LaunchKind.ReviewFlow)
                ? "Stopping it mid-round leaves the flow without a participant."
                : "Stopping it discards the review before it can report back.";

            await FrameCodec.WriteAsync(stream, LocalFrame.Error(
                $"{agentId} is a {ProtectionReason(record)}. {consequence} Pass --force to stop it anyway."), ct);

            return;
        }

        var reaped = await StopByPidRecordAsync(record);
        if (reaped) await ReleaseDiscardedAsync();

        await FrameCodec.WriteAsync(stream, LocalFrame.StopAck($"{agentId}\t{StatusText(reaped)}"), ct);
    }

    static string StatusText(bool confirmedStopped) => confirmedStopped ? "stopped" : "failed";

    /// <summary>How long a local stop waits for a cancelled launch to settle: a handshake stage cancels at
    /// once, but worktree creation takes no token and finishes first.</summary>
    static readonly TimeSpan LaunchCancelSettleWait = TimeSpan.FromSeconds(60);

    /// <summary>Refuses a stop without force that would cancel a protected launch, as its agent would be.</summary>
    static async Task<bool> RefuseProtectedStartingAsync(
            bool force, string agentId, CancellableLaunch[] starting, Stream stream, CancellationToken ct) {
        if (force || starting.FirstOrDefault(l => l.Kind != LaunchKind.Default) is not { } protectedLaunch) return false;

        await FrameCodec.WriteAsync(stream, LocalFrame.Error(
            $"{agentId} is a starting {KindText(protectedLaunch.Kind)} launch. Pass --force to cancel it anyway."), ct);

        return true;
    }

    /// <summary>Cancels the launches for this id and stops any agent one published anyway, past its last
    /// cancellation point.</summary>
    async Task<bool> CancelStartingLaunchesAsync(string agentId, CancellableLaunch[] launches) =>
        await SettleCancelledLaunchesAsync(launches)
        && (_agents.GetValueOrDefault(agentId) is not { } published || await StopAgentCoreAsync(published));

    /// <summary>Cancels launches: one still queued is refused when the lane reaches it, and one already
    /// started is waited for. False when one outlasts the wait; it then stops whatever it publishes itself.</summary>
    async Task<bool> SettleCancelledLaunchesAsync(CancellableLaunch[] launches) {
        foreach (var launch in launches) launch.Cancel();
        var started = launches.Where(l => l.HasStarted).ToArray();
        if (started.Length == 0) return true;

        try {
            await Task.WhenAll(started.Select(l => l.Settled)).WaitAsync(LaunchCancelSettleWait, _time);
        } catch (TimeoutException) {
            var outlasted = false;
            foreach (var launch in started) outlasted |= launch.Abandon();
            if (outlasted) return false;
        }

        return true;
    }

    /// <summary>Composer input from the owner's socket. Every outcome is one ack the composer can
    /// word — never an Error frame, never an escaped exception — and it is written only once the
    /// delivery core has settled, so an ack can never describe a write still in flight.</summary>
    public Task HandleLocalSendTextAsync(string payload, Stream stream, CancellationToken ct) =>
        WriteSendTextAckAsync(AnswerSendTextAsync(payload), stream, ct);

    /// <summary>The same composer input, carrying the ids of files the server holds. Its own frame
    /// rather than a member on the plain one: a daemon that predates it must refuse the message
    /// rather than deliver the text and silently drop the files.</summary>
    public Task HandleLocalSendTextWithAttachmentsAsync(string payload, Stream stream, CancellationToken ct) =>
        WriteSendTextAckAsync(AnswerSendTextWithAttachmentsAsync(payload), stream, ct);

    /// <summary>Renames a hosted agent's recorded session. Every outcome is one ack; each refusal
    /// is decided before the server is asked, and the status title changes only once the server
    /// has applied the rename.</summary>
    public async Task HandleLocalRenameAsync(string payload, Stream stream, CancellationToken ct) {
        var ack = await AnswerRenameAsync(payload);

        try {
            var json = JsonSerializer.Serialize(ack, RenameIpcJsonContext.Default.SessionRenameAckDto);
            await FrameCodec.WriteAsync(stream, LocalFrame.RenameJson(FrameType.SessionRenameAck, json), ct);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            _logger.LogDebug(ex, "SessionRename: the ack could not be written ({Reason})", ack.Reason ?? "applied");
        }
    }

    /// The server call runs on the daemon's lifetime, not the connection's: a client that hangs up
    /// mid-request must not leave an applied rename unshown.
    async Task<SessionRenameAckDto> AnswerRenameAsync(string payload) {
        SessionRenameDto? dto;
        try { dto = JsonSerializer.Deserialize(payload, RenameIpcJsonContext.Default.SessionRenameDto); }
        catch (JsonException) { dto = null; }

        if (dto?.AgentId is not { Length: > 0 } agentId || RenameWire.NormalizeTitle(dto.Title) is not { } title)
            return RefuseRename(SessionRenameReasons.Malformed);
        if (!_agents.TryGetValue(agentId, out var agent)) return RefuseRename(SessionRenameReasons.UnknownAgent);
        if (agent.IsPrivate) return RefuseRename(SessionRenameReasons.PrivateAgent);
        if (RunsDisabledSession(agent)) return RefuseRename(SessionRenameReasons.NoSession);
        if (dto.ExpectedUserSubject is not { } expected || expected != UserSubject)
            return RefuseRename(SessionRenameReasons.IdentityMismatch);
        if ((agent.SessionId ?? (agent.Runtime as IAcpTranscriptSource)?.AcpSessionId) is not { Length: > 0 } sessionId)
            return RefuseRename(SessionRenameReasons.NoSession);

        // Held across the server call and the apply, so a slower answer to an earlier request
        // cannot overwrite a later rename of the same agent.
        IDisposable turn;
        try {
            turn = await _renameGate.EnterAsync(agentId, _shutdownCts.Token);
        } catch (OperationCanceledException) {
            return RefuseRename(SessionRenameReasons.ServerError);
        }

        using (turn) {
            TitleRenameOutcome outcome;
            try {
                outcome = await _titleServer.RenameAsync(sessionId, title, _shutdownCts.Token);
            } catch (Exception ex) {
                _logger.LogDebug(ex, "SessionRename: the server call failed for {AgentId}", agentId);
                return RefuseRename(SessionRenameReasons.ServerError);
            }

            if (!outcome.Applied) return new SessionRenameAckDto(false, outcome.Reason ?? SessionRenameReasons.Refused, outcome.Title);

            var shown = outcome.Title ?? title;
            if (_titleLoop is { } loop) loop.ApplyRename(agent.Id, shown);
            else SetResolvedTitle(agent, shown);

            return new SessionRenameAckDto(true, null, shown);
        }
    }

    readonly KeyedAsyncGate _renameGate = new();

    static SessionRenameAckDto RefuseRename(string reason) => new(false, reason, null);

    string? _userSubject;

    /// The signed-in account's subject, read from the stored token; null when signed out.
    internal string? UserSubject => Volatile.Read(ref _userSubject);

    internal void SetUserSubjectForTest(string? subject) => SetUserSubject(subject);

    void SetUserSubject(string? subject) {
        if (Interlocked.Exchange(ref _userSubject, subject) != subject) _statusNotifier.Pulse();
    }

    /// A resolution that proves the account changes the subject; an expired token says nothing
    /// about which account is signed in, so it leaves the last one.
    void ObserveCredential(CredentialState state) {
        switch (state.Status) {
            // A machine credential carries no token-store resolution and names no user.
            case AuthStatus.Ok:
                SetUserSubject(SubjectOf(state.Resolution?.Tokens?.AccessToken));
                break;
            case AuthStatus.NotAuthenticated or AuthStatus.WrongServer or AuthStatus.NoAuthRequired:
                SetUserSubject(null);
                break;
        }
    }

    internal static string? SubjectOf(string? accessToken) =>
        accessToken is null ? null : JwtClaims.TryGetString(accessToken, "sub");

    /// A raw read: the subject names the account even on an expired token, and refreshing here
    /// would spend a rotating credential the refresh loop owns.
    async Task RefreshUserSubjectAsync(CancellationToken ct) {
        try {
            var stored = await _tokens.LoadForProfileAsync(_config.Profiles.Name, ct);
            var bound  = stored is not null && (stored.ServerUrl is null || ServerIdentity.SameServer(stored.ServerUrl, _config.ServerUrl));
            SetUserSubject(bound ? SubjectOf(stored!.AccessToken) : null);
        } catch (Exception ex) {
            if (!ct.IsCancellationRequested) _logger.LogDebug(ex, "Could not read the signed-in subject; keeping the last one");
        }
    }

    async Task WriteSendTextAckAsync(Task<SendTextAckDto> answering, Stream stream, CancellationToken ct) {
        var ack = await answering;

        try {
            var json = JsonSerializer.Serialize(ack, InputIpcJsonContext.Default.SendTextAckDto);
            await FrameCodec.WriteAsync(stream, LocalFrame.InputJson(FrameType.SendTextAck, json), ct);
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            _logger.LogDebug(
                ex, "SendText: the ack could not be written; the delivery already settled ({Reason})",
                ack.Reason ?? ack.Outcome);
        }
    }

    async Task<SendTextAckDto> AnswerSendTextAsync(string payload) {
        SendTextDto? dto;
        try { dto = JsonSerializer.Deserialize(payload, InputIpcJsonContext.Default.SendTextDto); }
        catch (JsonException) { dto = null; }

        if (!InputWire.IsStructurallyValid(dto)) return Refuse(SendTextReasons.Malformed, "expected {\"agent_id\",\"text\"}");

        return await AnswerSendTextCoreAsync(dto!.AgentId, dto.Text, null);
    }

    /// <summary>The attachment-bearing frame's own decode. An empty list is malformed rather than a
    /// text-only delivery: this frame exists to carry files, so an empty one is a client that meant
    /// to send the plain frame and a silent downgrade would hide the bug from both ends.</summary>
    async Task<SendTextAckDto> AnswerSendTextWithAttachmentsAsync(string payload) {
        SendTextWithAttachmentsDto? dto;
        try { dto = JsonSerializer.Deserialize(payload, InputIpcJsonContext.Default.SendTextWithAttachmentsDto); }
        catch (JsonException) { dto = null; }

        if (!InputWire.IsStructurallyValid(dto))
            return Refuse(SendTextReasons.Malformed, "expected {\"agent_id\",\"text\",\"attachment_ids\"}");
        if (dto!.AttachmentIds.Length == 0) return Refuse(SendTextReasons.Malformed, "send_text carries no attachments");

        return await AnswerSendTextCoreAsync(dto.AgentId, dto.Text, dto.AttachmentIds);
    }

    /// <summary>What both composer frames share once decoded. A protected kind and an agent that has
    /// ended are refused BEFORE the delivery core: one is addressed through the flow protocol rather
    /// than typed at, the other has nothing to accept the text. A starting agent takes it: its runtime
    /// holds the text behind the launch prompt and any open dialog, as it does a server message. A quit rides
    /// <see cref="StopAgentCoreAsync"/> rather than the server-origin stop handler, which refuses a
    /// private agent — a composer typing at its own local agent would otherwise be acked for a stop
    /// that never happened.</summary>
    async Task<SendTextAckDto> AnswerSendTextCoreAsync(string agentId, string text, string[]? attachmentIds) {
        if (string.IsNullOrWhiteSpace(text) && attachmentIds is not { Length: > 0 })
            return Refuse(SendTextReasons.TextEmpty, "text is empty");
        if (Encoding.UTF8.GetByteCount(text) > InputWire.MaxTextBytes)
            return Refuse(SendTextReasons.TooLarge, $"text exceeds {InputWire.MaxTextBytes} bytes");
        if (!_agents.TryGetValue(agentId, out var agent)) return Refuse(SendTextReasons.NoSuchAgent, $"no agent {agentId}");
        if (!AcceptsTypedInput(agent.Kind)) return Refuse(SendTextReasons.ProtectedKind, ProtectionReason(agent));
        if (agent.Status is "Completed" or "Failed") return Refuse(SendTextReasons.NotRunning, $"agent is {agent.Status}");
        // A quit becomes a daemon-side stop, which for a review agent would skip the confirmed Stop.
        if (agent.Kind != LaunchKind.Default && !agent.Runtime.EmitsTerminalOutput && IsQuitCommand(text))
            return Refuse(SendTextReasons.ProtectedKind, $"{ProtectionReason(agent)}: use Stop to end it");

        // Named refusals rather than the delivery core's one drop token: the composer shows the
        // wording to the person who picked the files, and can keep their text to retry without them.
        // The core refuses the same cases again, on the same wordings, for the server-dispatched lane.
        if (attachmentIds is { Length: > 0 }) {
            if (AttachmentIds.Validate(attachmentIds) is { } invalid) return Refuse(SendTextReasons.AttachmentsRefused, invalid);

            if (agent is { Placement: AttachmentPlacement.Worktree, Work: WorkLocation.BorrowedCwd or WorkLocation.InPlace })
                return Refuse(SendTextReasons.AttachmentsRefused, AttachmentRefusals.NeedsOwnedWorktree);

            if (!agent.Runtime.EmitsTerminalOutput && IsQuitCommand(text))
                return Refuse(SendTextReasons.AttachmentsRefused, AttachmentRefusals.QuitTakesNone);
        }

        InputDeliveryOutcome outcome;

        try { outcome = await DeliverInputAsync(agent, text, attachmentIds, fromOwner: true); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return Refuse(SendTextReasons.DeliveryFailed, ex.Message); }

        switch (outcome.Kind) {
            case InputDeliveryKind.Delivered:
                return new SendTextAckDto(true, null, null, SendTextOutcomes.Delivered);

            case InputDeliveryKind.QuitRequested:
                LogSendInputQuitCommand(agent.Id, agent.Runtime.Vendor);

                return await StopAgentCoreAsync(agent)
                    ? new SendTextAckDto(true, null, null, SendTextOutcomes.Stopped)
                    : Refuse(SendTextReasons.StopFailed, "the agent did not stop");

            // The core's drop reasons are spelled identically to the wire's, so they pass through
            // unchanged rather than through a mapping that could drift out of step with either set.
            default:
                return Refuse(outcome.Reason!, outcome.Error);
        }
    }

    static SendTextAckDto Refuse(string reason, string? error) => new(false, reason, error);

    /// <summary>The owner's request to compact an agent, through the gate the server's request passes: refused while a
    /// prompt is open or an earlier compaction runs, and acknowledged once the runtime has it.</summary>
    public Task HandleLocalCompactAsync(string agentId, Stream stream, CancellationToken ct) =>
        WriteSendTextAckAsync(AnswerCompactAsync(agentId), stream, ct);

    async Task<SendTextAckDto> AnswerCompactAsync(string agentId) {
        if (!_agents.TryGetValue(agentId, out var agent)) return Refuse(SendTextReasons.NoSuchAgent, $"no agent {agentId}");
        if (agent.Status is "Completed" or "Failed") return Refuse(SendTextReasons.NotRunning, $"agent is {agent.Status}");

        // The gate's drop reasons are spelled as the wire's.
        if (StartCompaction(agent, Guid.NewGuid(), out var written) is { } refusal) {
            LogCompactionRefused(agent.Id, agent.Runtime.Vendor, refusal);

            return Refuse(refusal, null);
        }

        LogCompactionStarted(agent.Id, agent.Runtime.Vendor);

        try {
            if (written is not null) await written;
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            return Refuse(SendTextReasons.DeliveryFailed, ex.Message);
        }

        return new SendTextAckDto(true, null, null, SendTextOutcomes.Delivered);
    }

    /// <summary>
    /// Spawn a new agent from a local <c>agent start</c> request, then attach the requesting
    /// client. The agent runs <b>PrivateLocal</b> (no per-agent server calls) in either an
    /// owned worktree (<c>--worktree</c>) or the user's borrowed cwd (default in-place).
    /// </summary>
    public async Task HandleLocalSpawnAsync(LocalFrame spawn, Stream stream, CancellationToken ct) {
        using var admission = _admission.TryAdmit();
        if (admission is null) {
            await FrameCodec.WriteAsync(stream, LocalFrame.Error("This daemon is being renamed; start the agent on the renamed daemon."), ct);
            return;
        }

        await HandleAdmittedLocalSpawnAsync(spawn, stream, ct);
    }

    async Task HandleAdmittedLocalSpawnAsync(LocalFrame spawn, Stream stream, CancellationToken ct) {
        var (vendor, work, isPrivate, cwd, args, cols, rows, startTitle, accountId) = FrameCodec.Spawn(spawn);

        if (!_launchers.TryGetValue(vendor, out var launcher)) {
            await StartHostedLocallyAsync(spawn, stream, ct);
            return;
        }

        if (!Directory.Exists(cwd)) {
            await FrameCodec.WriteAsync(stream, LocalFrame.Error($"Directory does not exist: {cwd}"), ct);
            return;
        }

        var resolution = ResolveAccount(vendor, accountId);

        if (resolution.Refusal is { } refusal) {
            await FrameCodec.WriteAsync(stream, LocalFrame.Error(refusal), ct);
            return;
        }

        var           agentId       = Guid.NewGuid().ToString("N");
        AgentInstance agent;
        DateTime      spawnedAtUtc;
        WorktreeInfo? ownedWorktree = null; // tracked so a failure after creation cleans it up
        string?       permissionMode;
        LaunchRecording? recording  = null;

        try {
            var worktree = work == WorkLocation.OwnedWorktree
                ? ownedWorktree = await _worktreeManager.CreateAsync(cwd)
                : WorktreeInfo.Borrowed(cwd);

            var ctx = new LauncherContext(
                agentId, cwd, worktree, Prompt: null, Model: "", Effort: null,
                Tools: null, IsReview: false, IsReviewFlow: false, Review: null, ReviewLaunch: null,
                Account: resolution.Account
            ) {
                Work = work
            };

            var before = work == WorkLocation.OwnedWorktree ? WorktreeManager.StampDaemonPaths(worktree.Path) : null;
            try { launcher.Prepare(ctx); }
            finally { if (before is not null) WorktreeManager.RecordDaemonBaseline(worktree.Path, before); }
            var built = launcher.BuildPassthrough(ctx, args);
            permissionMode = built.PermissionMode;

            // Records to the account either way. Keep KCAP_URL and re-add ANTHROPIC_API_KEY so
            // normal local auth survives UnixPtyProcess.Spawn's headless scrub (it applies
            // extraEnv after unsetenv).
            var env = new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(_config.ServerUrl)) env[ProfileOverrides.UrlVar] = _config.ServerUrl;
            var apiKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
            if (!string.IsNullOrEmpty(apiKey)) env["ANTHROPIC_API_KEY"] = apiKey;

            if (!isPrivate) {
                // Register like a UI-launched agent: hosted env so it's visible/drivable from the
                // owner's web UI, the session links via KCAP_AGENT_ID, and permissions route
                // through the daemon bridge. --private omits all of this.
                env[HostedAgent.RenderedVar] = HostedAgent.Rendered;
                env[HostedAgent.AgentIdVar]  = agentId;
                HostedLaunchMarkers.ApplyLocal(env, agentId, _config.Name);
                if (_permissionBridge.BaseUrl is { } bridgeUrl) env[HostedAgent.BridgeUrlVar] = bridgeUrl;
            } else {
                HostedLaunchMarkers.ApplyPrivateLocal(env);
            }

            var removeEnv = resolution.Account is { } account
                ? VendorHomeEnv.Apply(env, vendor, account, _config.Home)
                : FrozenSet<string>.Empty;

            // The process's first hook can run before anything after the spawn has, so the claim comes first.
            recording = await RecordLaunchAsync(agentId, vendor, built.SessionId, isPrivate, worktree, resolution.Account, skipTitle: false);

            spawnedAtUtc = _time.GetUtcNow().UtcDateTime;
            var pty     = _ptyFactory.Spawn(launcher.CliPath, built.Args, worktree.Path, env, cols, rows, removeEnv);
            var runtime = new PtyHostedAgentRuntime(vendor, pty, _time, logger: _logger, inputLog: recording?.InputLog, agentId: agentId);

            var startedAtUtc = _time.GetUtcNow().UtcDateTime;

            agent = new AgentInstance(agentId, null, "", null, cwd, vendor, runtime, worktree, new CancellationTokenSource(), resolution.Account) {
                CreatedAt = startedAtUtc, LastOutputAt = startedAtUtc,
                VendorSession = built.SessionId,
                // Every launch path goes through CreateActivityClock(), even this PTY-only one that stamps
                // no stage: a hand-built clock is how the stage-report wiring goes silently missing.
                ActivityClock  = CreateActivityClock(),
                IsPrivate      = isPrivate,
                StartTitle     = startTitle,
                Work           = work,
                McpConfigPath  = built.McpConfigPath,
                CurrentCols    = cols,
                CurrentRows    = rows,
                Placement      = _runtimeFactories.TryGetValue(vendor, out var factory)
                    ? factory.AttachmentPlacementFor(LaunchKind.Default)
                    : AttachmentPlacement.Worktree
            };
            if (!isPrivate && IsClaude(vendor)) ListClaudeCommands(agent, worktree.Path);
            PublishAgent(agent);
            if (recording is { Claimed: true }) _recorder!.StartForAgent(recording.Source);
        } catch (Exception ex) {
            if (recording is not null) _recorder!.ReleaseLaunch(recording);

            // Don't leak a daemon-created worktree if Prepare / passthrough-arg building /
            // spawn fails after the worktree was created (mirrors the server launch path).
            if (ownedWorktree is { } leaked) {
                try { await RemoveOwnedWorktreeAsync(leaked, agentId); } catch { /* best-effort */ }
            }

            await FrameCodec.WriteAsync(stream, LocalFrame.Error($"Launch failed: {ex.Message}{(launcher.IsAvailable() ? "" : $"\n{NotInstalled(vendor)}")}"), ct);
            return;
        }

        WriteLedger(agent, cmd: null, "local", consent: null, permissionMode);

        // Register like a UI launch (no-op for --private). Best-effort: a registration hiccup
        // must not break the local terminal session.
        try { await RegisterAgentAsync(agent); }
        catch (Exception ex) { LogLocalRegisterFailed(ex, agentId); }

        _ = ReadAgentOutputAsync(agent);
        _ = DetectSessionIdAsync(agent, vendor, spawnedAtUtc);
        await AttachClientLoopAsync(agent, stream, ct);
    }

    /// <summary>A hosted agent's hook handing over a source it found no recorder for: a subagent, or a session the agent
    /// moved to. Refused for anything but a live hosted Claude agent of this daemon and a transcript of that agent's, and
    /// the hook then starts a watcher, as it does for any source the daemon won't take.</summary>
    public async Task HandleLocalRecordSourceAsync(string payload, Stream stream, CancellationToken ct) {
        RecordSourceDto? source = null;

        try {
            source = JsonSerializer.Deserialize(payload, RecordingIpcJsonContext.Default.RecordSourceDto);
        } catch (JsonException) {
            // Refused below.
        }

        var answer = source is null ? RecordingIpc.Refused : await RecordHandedSourceAsync(source, ct);

        await FrameCodec.WriteAsync(stream, LocalFrame.RecordSourceAck(answer), ct);
    }

    async Task<string> RecordHandedSourceAsync(RecordSourceDto source, CancellationToken ct) {
        if (_recorder is not { } recorder || !IsClaude(source.Vendor) || SessionIds.Canonical(source.SessionId) is not { } session) return RecordingIpc.Refused;

        var handed = new RecordedSource(source.AgentId, session, SessionIds.Canonical(source.SubagentId), source.TranscriptPath, "claude", source.Cwd, source.SkipTitle);

        // A source held here stays this daemon's whatever its server last said, and a hook told otherwise would take its
        // claim and start a second recorder. Short of that, no answer from the server decides nothing.
        if (recorder.Holds(handed.Key)) {
            if (_agents.TryGetValue(source.AgentId, out var holder)) holder.MovedTo.TryAdd(session, 0);

            return RecordingIpc.Recording;
        }
        if (recorder.Undecided) return RecordingIpc.NotYet;

        if (!recorder.Enabled || !_agents.TryGetValue(source.AgentId, out var agent) || agent.IsPrivate || !IsClaude(agent.Vendor) || agent.IsCleanupStarted) return RecordingIpc.Refused;

        var paths = ClaudePathsFor(agent.Account);

        if (HandedTranscript.Locate(source.TranscriptPath, session, source.SubagentId, paths.Projects) is not { } transcript)
            return Disown(agent, source, "it is not a transcript of that session under the agent's Claude projects");

        if (RefusalOf(source, agent, session, paths, transcript.Project) is { } refusal) return Disown(agent, source, refusal);

        if (!await recorder.TryRecordAsync(handed with { TranscriptPath = transcript.Path }, ct)) return RecordingIpc.Refused;

        agent.MovedTo.TryAdd(session, 0);

        return RecordingIpc.Recording;
    }

    string Disown(AgentInstance agent, RecordSourceDto source, string refusal) {
        LogHandedSourceRefused(agent.Id, source.TranscriptPath, refusal);

        return RecordingIpc.NotTheAgents;
    }

    string? RefusalOf(RecordSourceDto source, AgentInstance agent, string session, ClaudePaths paths, string project) {
        if (_agents.Values.Any(other => other.Id != agent.Id && IsSessionOf(other, session))) return "that session is another agent's";

        if (!IsSessionOf(agent, session) && !IsProjectOf(agent, paths, project)) return "that session is neither the agent's nor in its project";

        if (source.Cwd is { } cwd && !CanonicalPath.IsWithin(cwd, agent.Worktree.Path) && !CanonicalPath.IsWithin(cwd, agent.RepoPath))
            return "its working directory is outside the agent's checkout";

        return null;
    }

    static bool IsSessionOf(AgentInstance agent, string session) =>
        new[] { agent.SessionId, agent.VendorSession, agent.ResumedSessionId }.Any(id => SessionIds.Canonical(id) == session);

    // Claude's own spelling of the directory is what discovery found, and a link in the checkout's path spells it another way.
    static bool IsProjectOf(AgentInstance agent, ClaudePaths paths, string project) =>
        new[] { paths.ProjectDir(agent.Worktree.Path), paths.ProjectDir(CanonicalPath.Resolve(agent.Worktree.Path)), Path.GetDirectoryName(agent.TranscriptPath) }
            .Any(directory => directory is not null && PathComparison.Equal(CanonicalPath.Resolve(directory), project));

    /// <summary>A terminal session's hook handing over a source. Refused unless the hook resolved this daemon's own
    /// profile, server and directories, the session's agent process is running, and the transcript is that session's:
    /// a Claude one under the Claude projects the hook resolved, which are this daemon's own or a registered account's, and
    /// a Cursor one under this daemon's own Cursor projects. The hook then starts a watcher, as it does for any source the
    /// daemon won't take.</summary>
    public async Task HandleLocalRecordTerminalSourceAsync(string payload, Stream stream, CancellationToken ct) {
        RecordTerminalSourceDto? source = null;

        try {
            source = JsonSerializer.Deserialize(payload, RecordingIpcJsonContext.Default.RecordTerminalSourceDto);
        } catch (JsonException) {
            // Refused below.
        }

        var answer = source is null || !IsComplete(source) ? RecordingIpc.Refused : await RecordTerminalSourceAsync(source, ct);

        try {
            await FrameCodec.WriteAsync(stream, LocalFrame.RecordSourceAck(answer), ct);
        } catch (IOException) {
            // The hook's budget ran out first. Of this take and its spawn, whichever reached the spawn lock first records the source.
        }
    }

    // The record's types say nothing of what came over the socket: a field sent as null arrives as null.
    static bool IsComplete(RecordTerminalSourceDto source) =>
        source.ProcessId > 1
     && new[] { source.SessionId, source.TranscriptPath, source.Vendor, source.Profile, source.ServerUrl, source.ConfigDir, source.WatcherDir, source.ProcessToken }
            .All(field => !string.IsNullOrEmpty(field))
     && (!IsClaude(source.Vendor) || !string.IsNullOrEmpty(source.ClaudeHome));

    // There is no agent to tie the source to. The socket is the user's own, so whoever asks could start a watcher on any
    // file; what is checked here is that this daemon records what that hook's watcher would have, to the same server, under
    // the same claims and disable markers, and reads the session's transcript where its vendor keeps it, with its links followed.
    async Task<string> RecordTerminalSourceAsync(RecordTerminalSourceDto source, CancellationToken ct) {
        if (_recorder is not { } recorder || TerminalVendor(source) is not { } vendor || SessionIds.Canonical(source.SessionId) is not { } session)
            return RecordingIpc.Refused;

        var handed = new RecordedSource(null, session, SessionIds.Canonical(source.SubagentId), source.TranscriptPath, vendor, source.Cwd, source.SkipTitle);

        // Ahead of what this daemon holds: a hook on another profile goes to another server, which a recorder here never reaches.
        if (TerminalRefusal(source) is { } refusal) return RefuseTerminal(handed.Key, refusal);

        // Answered as recording, the hook would leave the session to a recorder that has stopped beating its claim. Refused,
        // it takes the claim for a watcher, and this daemon's recorder stops when it finds the claim gone.
        if (recorder.Holds(handed.Key))
            return recorder.HoldsFresh(handed.Key) ? RecordingIpc.Recording : RefuseTerminal(handed.Key, "its claim here has gone stale, so a watcher takes it");

        if (recorder.Undecided) return RecordingIpc.NotYet;
        if (!recorder.Enabled) return RecordingIpc.Refused;

        if (TerminalTranscript(source, vendor, session) is not { } transcript)
            return RefuseTerminal(handed.Key, vendor == "claude"
                ? "it is not a transcript of that session under the Claude projects the hook resolved"
                : "it is not a transcript of that session under this daemon's Cursor projects");

        var process = new ProcessIncarnation(source.ProcessId, source.ProcessToken);
        if (recorder.HasExited(process)) return RefuseTerminal(handed.Key, "its agent process has exited");

        return await recorder.TryRecordAsync(handed with { TranscriptPath = transcript, Process = process }, ct) ? RecordingIpc.Recording : RecordingIpc.Refused;
    }

    // A Cursor subagent's transcript names nothing of its parent, so its source stays with a watcher.
    static string? TerminalVendor(RecordTerminalSourceDto source) =>
        IsClaude(source.Vendor) ? "claude"
      : string.Equals(source.Vendor, "cursor", StringComparison.OrdinalIgnoreCase) && source.SubagentId is null ? "cursor"
      : null;

    string? TerminalTranscript(RecordTerminalSourceDto source, string vendor, string session) =>
        vendor == "claude"
            ? HandedTranscript.Locate(source.TranscriptPath, session, source.SubagentId, new ClaudePaths(_config.Home, source.ClaudeHome).Projects)?.Path
            : CursorHandedTranscript.Locate(source.TranscriptPath, session, _harnesses.Of<CursorHarness>().Paths);

    string? TerminalRefusal(RecordTerminalSourceDto source) {
        if (source.Profile != _config.ProfileNameOrNull) return $"the hook runs under profile {source.Profile}, and this daemon serves {_config.ProfileNameOrNull}";

        if (ServerIdentity.Canonicalize(source.ServerUrl) is not { } server || server != ServerIdentity.Canonicalize(_config.ServerUrl))
            return "the hook sends to another server";

        if (!SameDirectory(source.ConfigDir, _config.ConfigRoot.Directory)) return "the hook reads another config directory";

        if (!SameDirectory(source.WatcherDir, WatcherPaths.FromEnvironment(_config.ConfigRoot).Directory)) return "the hook keeps its claims in another directory";

        if (!IsClaude(source.Vendor)) return null;

        return source.ClaudeHome is { } claudeHome && ClaudeHomes().Any(home => SameDirectory(claudeHome, home))
            ? null
            : "the hook reads a Claude directory that is neither this daemon's nor a registered account's";
    }

    // Where this daemon would read a Claude transcript itself: its own Claude directory and each registered account's.
    IEnumerable<string> ClaudeHomes() {
        yield return ClaudePathsFor(null).Home;

        foreach (var account in (_config.Accounts?.TryLoad()?.Accounts ?? []).Where(registered => registered.Vendor == HarnessId.Claude))
            yield return AccountLayouts.Claude(_config.Home, account.Directory).Home;
    }

    static bool SameDirectory(string hook, string own) =>
        Path.IsPathFullyQualified(hook) && PathComparison.Equal(Path.TrimEndingDirectorySeparator(CanonicalPath.Resolve(hook)), Path.TrimEndingDirectorySeparator(CanonicalPath.Resolve(own)));

    string RefuseTerminal(string key, string refusal) {
        LogTerminalSourceRefused(key, refusal);

        return RecordingIpc.Refused;
    }

    /// <summary>A hook's ask for a source's final drain. A hook that stops waiting has still asked, so the drain runs
    /// with nobody left to answer. This daemon's own stop is what ends the wait, and the drain outlives that too.</summary>
    public async Task HandleLocalFinishSourceAsync(string request, Stream stream, CancellationToken ct) {
        var (key, from) = RecordingIpc.ReadFinish(request);
        var finished    = _recorder is { } recorder && await recorder.FinishForHookAsync(key, from, ct);

        try {
            await FrameCodec.WriteAsync(stream, LocalFrame.FinishSourceAck(finished ? RecordingIpc.Finished : RecordingIpc.NotHeld), ct);
        } catch (IOException) {
            // The hook's budget ran out first.
        }
    }

    /// <summary><c>kcap disable</c> on a session this daemon may be recording. Off every lane an agent's launch or a
    /// server's command runs on, and the recorder answers within its own bound. A command that stops waiting has still
    /// asked, and the stop has already happened.</summary>
    public async Task HandleLocalDisableSessionAsync(string sessionId, Stream stream, CancellationToken ct) {
        // Where this daemon reads it, which a daemon under another config directory doesn't share: a restart would otherwise
        // pick the session up again. The id names a file, and any local process can send the frame.
        var markFailed = false;
        var isSession  = SessionIds.TryFileName(sessionId, out var session);

        if (isSession) {
            try {
                DisabledSessions.Mark(session, _config.ConfigRoot);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                LogDisableMarkFailed(ex, session);
                markFailed = true;
            }

            LocalHistory.NoteDeletion(_config.ConfigRoot, session);
        }

        var outcome = _recorder is { } recorder ? await recorder.DisableSessionAsync(sessionId, ct) : RecordingDisable.NotHeld;

        var historyLeft = isSession && !await DeleteHistoryAsync(session);

        var answer = new DisableSessionAckDto(outcome switch {
            RecordingDisable.Stopped       => RecordingIpc.Stopped,
            RecordingDisable.SendInFlight  => RecordingIpc.SendInFlight,
            RecordingDisable.StillStopping => RecordingIpc.StillStopping,
            _                              => RecordingIpc.NotHeld,
        }, HostsLiveOutput(sessionId), _config.ServerUrl, HistoryLeft: historyLeft, MarkFailed: markFailed);

        try {
            await FrameCodec.WriteAsync(stream, LocalFrame.DisableSessionAck(JsonSerializer.Serialize(answer, RecordingIpcJsonContext.Default.DisableSessionAckDto)), ct);
        } catch (IOException) {
            // The command's budget ran out first.
        }
    }

    /// <summary>How long a disable waits for the history to go. With <see cref="DaemonRecorder.DisableBound"/> it stays within
    /// what the command waits, or how the recording stopped would go unsaid.</summary>
    static readonly TimeSpan HistoryDeleteBound = TimeSpan.FromSeconds(2);

    /// <summary>Whether or not this daemon keeps history now: what is there can be from a run that did. A deletion that
    /// outlasts <see cref="HistoryDeleteBound"/> goes on, and one the daemon's exit cuts short is finished by the next boot.</summary>
    /// <returns>False when some of it is, or may still be, there.</returns>
    async Task<bool> DeleteHistoryAsync(string session) {
        // Off this thread, because waiting for a store or a lock can block it.
        var deleting = Task.Run(async () => {
            var left = await LocalHistory.DeleteAsync(_config.ConfigRoot, session, path => new SqliteSessionHistory(path, _time), CancellationToken.None);
            if (left is not null) LogDisableHistoryLeft(session, left);

            return left is null;
        });

        try {
            return await deleting.WaitAsync(HistoryDeleteBound, _time);
        } catch (TimeoutException) {
            return false;
        }
    }

    /// <summary>Finishes what a disable began and an exit cut short. Beside the boot, which a store can hold up. Never throws.</summary>
    Task FinishHistoryDeletionsAsync() => Task.Run(async () => {
        try {
            foreach (var (session, reason) in await LocalHistory.FinishDeletionsAsync(_config.ConfigRoot, path => new SqliteSessionHistory(path, _time), CancellationToken.None))
                LogDisableHistoryLeft(session, reason);
        } catch (Exception ex) {
            LogHistoryDeletionsUnfinished(ex);
        }
    });

    // A disable leaves a live agent's output going, whichever runtime carries it, so the person has to be told: a PTY's
    // terminal mirror, or an ACP agent's transcript, whose forwarder starts at the bind and sends what came before it.
    bool HostsLiveOutput(string sessionId) =>
        SessionIds.Canonical(sessionId) is { } session && _agents.Values.Any(agent =>
            agent is { IsServerSilent: false, IsCleanupStarted: false }
         && (agent.CloudSink is not null || agent.Runtime is IAcpTranscriptSource)
         && SessionIdsOf(agent).Any(id => SessionIds.Canonical(id) == session));

    /// <summary>Attach an existing agent to a local client (used by <c>kcap agent attach</c>).</summary>
    public Task HandleLocalAttachAsync(string agentId, Stream stream, CancellationToken ct, bool reportRuntime = false) {
        if (!_agents.TryGetValue(agentId, out var agent))
            return FrameCodec.WriteAsync(stream, LocalFrame.NoSuchAgent(agentId), ct);

        // A runtime that emits no terminal output has nothing for a terminal to attach TO: its
        // stdout is protocol traffic (agy's NDJSON, ACP's JSON-RPC), and its output buffer is
        // therefore always empty. Attaching anyway painted a blank screen that never repaints and
        // only admitted the problem if the user typed (AttachClientLoopAsync's raw-input refusal) —
        // indistinguishable from a wedged daemon. Refuse by name instead, and say where the agent
        // actually lives. Decided here rather than in the CLI: `kcap agent attach` sends a full id
        // verbatim without fetching the agent table, so the client cannot know the vendor.
        if (!agent.Runtime.EmitsTerminalOutput)
            return FrameCodec.WriteAsync(stream, LocalFrame.Error(
                $"{agentId} is a hosted {agent.Runtime.Vendor} agent — it has no terminal to attach to. "
              + "Drive it from the dashboard."), ct);

        // The daemon, not the client, decides whether this attach carries input.
        return AttachClientLoopAsync(agent, stream, ct, readOnly: !AcceptsTypedInput(agent.Kind), reportRuntime);
    }

    /// A PR-review agent is a dialogue the reviewer types into; a flow participant is driven only
    /// through the flow protocol. Any other kind fails safe as read-only. Stop protection is a
    /// separate rule: both review kinds still need --force to stop.
    internal static bool AcceptsTypedInput(LaunchKind kind) => kind is LaunchKind.Default or LaunchKind.Review;

    /// Human-readable "why is this read-only/refused", carried on the AttachedReadOnly frame and
    /// the not-live StopV2 refusal below (which reads the same kind from a persisted PID record
    /// instead of a live AgentInstance).
    static string ProtectionReason(AgentInstance agent) => ProtectionReason(agent.Kind.ToString(), agent.FlowRunId, agent.FlowRole);

    static string ProtectionReason(AgentPidRecord record) => ProtectionReason(record.Kind, record.FlowRunId, record.FlowRole);

    /// A kind this build doesn't recognise reports its own name rather than being mislabelled as
    /// "review" — mirrors KindText's fail-safe shape.
    static string ProtectionReason(string kind, string? flowRunId, string? flowRole) {
        var label = kind switch {
            nameof(LaunchKind.ReviewFlow) => "review-flow",
            nameof(LaunchKind.Review)     => "review",
            _                             => kind,
        };
        var role = string.IsNullOrEmpty(flowRole) ? "" : $", role {flowRole}";
        var flow = string.IsNullOrEmpty(flowRunId) ? "" : $" (flow {flowRunId}{role})";

        return $"{label} agent{flow}";
    }

    /// <summary>
    /// Registers a local sink, replays the agent's buffered output once, then pumps the
    /// client's input (stdin/resize) until it detaches or disconnects. The agent keeps
    /// running either way — the sink is just removed.
    /// </summary>
    internal async Task AttachClientLoopAsync(
            AgentInstance agent, Stream stream, CancellationToken ct, bool readOnly = false, bool reportRuntime = false) {
        // One NetworkStream, two writers (the sink's Stdout frames + Attached/Exited here):
        // serialise all writes through this lock. Reads (the input loop) are independent.
        var writeLock = new SemaphoreSlim(1, 1);

        async Task Send(LocalFrame f) {
            await writeLock.WaitAsync(ct);
            try { await FrameCodec.WriteAsync(stream, f, ct); } finally { writeLock.Release(); }
        }

        var sink = new LocalSocketSink(capacity: 4096, (chunk, _) => Send(LocalFrame.Stdout(chunk)));

        // Snapshot the replay buffer AND register the sink atomically under SinksLock (paired
        // with the read loop's locked append+enqueue) so no chunk is both replayed and sent
        // live, and none is dropped between the two.
        byte[] snapshot;
        lock (agent.SinksLock) {
            snapshot = agent.OutputBuffer.Snapshot();
            agent.LocalSinks.Add(sink);
        }

        try {
            // Bounded replay BEFORE any live chunk so the client paints a coherent screen.
            if (reportRuntime) await Send(LocalFrame.RuntimeStarted(StartedAtOf(agent)));
            await Send(readOnly
                ? FrameCodec.AttachedReadOnly(agent.Id, ProtectionReason(agent), snapshot)
                : FrameCodec.Attached(agent.Id, snapshot));
            var pump = sink.RunAsync(ct);

            // Break this read loop when the agent exits on its own (CleanupAgentAsync trips
            // ExitedCts) — not only on client input — so a self-exiting agent (e.g. /exit)
            // doesn't leave us blocked here and never flush the final output or send Exited.
            using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct, agent.ExitedCts.Token);

            // ...and break it when the sink force-detaches (overflow / send failure). The sink
            // stops accepting output and completes its channel, so its pump finishes with
            // Detached set; without this the client keeps typing into a dead output path
            // (blind). Cancelling ends the loop so the client disconnects and reattaches for a
            // fresh replay — the intended force-detach behaviour.
            var detachMonitor = pump.ContinueWith(
                _ => { if (sink.Detached) { try { loopCts.Cancel(); } catch (ObjectDisposedException) { } } },
                TaskScheduler.Default
            );

            try {
                while (!loopCts.Token.IsCancellationRequested) {
                    var f = await FrameCodec.ReadAsync(stream, loopCts.Token);
                    if (f is null || f.Type == FrameType.Detach) break;

                    if (f.Type == FrameType.Stdin) {
                        if (readOnly) continue; // protected agent: input is never delivered

                        // A local client's Enter is the input-delivery edge for a PTY agent: the
                        // desktop composer and terminal both arrive here, never through
                        // HandleSendInput, and a hook may not report the submit at all. Sampled
                        // before the write so a wait that begins during it survives.
                        var waitGeneration = agent.ActivityClock.WaitGeneration;

                        var submit = IsSubmit(f.Bytes);
                        if (!submit) agent.ActivityClock.NoteViewerInput();

                        try {
                            await agent.Runtime.SendRawInputAsync(f.Bytes);
                            if (submit) agent.ActivityClock.ClearAwaitingInputSince(waitGeneration);
                        } catch (NotSupportedException) {
                            // ACP-backed runtimes (e.g. cursor) have no raw-input surface —
                            // AcpHostedAgentRuntime.SendRawInputAsync throws by design. Tell the
                            // client and detach gracefully instead of letting the exception
                            // escape the read loop and crash the attach handler.
                            try { await Send(LocalFrame.Error("This agent does not support local attach input")); } catch { /* client already gone */ }

                            break;
                        }
                    } else if (f.Type == FrameType.Resize) {
                        // A read-only viewer must not enter ClientDims, or the min-clamp would
                        // let an observer shrink the participant's terminal.
                        if (!readOnly) ApplyResizeClamp(agent, sink, f.Cols, f.Rows);
                    }
                }
            } catch (Exception ex) when (ex is EndOfStreamException or IOException or OperationCanceledException) {
                /* client gone or session ended */
            } finally {
                sink.Complete();
                await pump.ConfigureAwait(false);
                await detachMonitor.ConfigureAwait(false); // ensure the cancel ran before loopCts disposes
            }

            if (sink.Detached && !agent.Runtime.HasExited) {
                // We dropped this client because its output overflowed — tell it so the user
                // reattaches (a fresh `kcap agent attach` replays the buffer from a clean frame).
                try { await Send(LocalFrame.Error("terminal output overflowed — detached; reattach with `kcap agent attach`")); } catch { /* client already gone */ }
            }

            if (agent.Runtime.HasExited) {
                try { await Send(LocalFrame.Exited(agent.Runtime.ExitCode ?? 0)); } catch { /* client already gone */ }
            }
        } finally {
            bool queued;

            lock (agent.SinksLock) {
                agent.LocalSinks.Remove(sink);
                agent.ClientDims.Remove(sink);
                ClampPtyLocked(agent); // a departing (possibly smaller) client must not leave the rest clamped
                queued = QueueSizeLocked(agent);
            }

            // A detach can grow the PTY (the smaller client left) — re-announce so web viewers re-lock.
            if (!queued && !agent.IsPrivate) _ = SafeSendDimsAsync(agent);
        }
    }

    internal static bool IsSubmit(byte[] input) => Array.IndexOf(input, (byte) '\r') >= 0 || Array.IndexOf(input, (byte) '\n') >= 0;

    void ApplyResizeClamp(AgentInstance agent, ITerminalSink sink, ushort cols, ushort rows) {
        bool queued;

        lock (agent.SinksLock) {
            agent.ClientDims[sink] = new AgentInstance.Dim(cols, rows);
            ClampPtyLocked(agent);
            queued = QueueSizeLocked(agent);
        }

        // Announce the new clamped size so registered agents' web viewers re-lock.
        if (!queued && !agent.IsPrivate) _ = SafeSendDimsAsync(agent);
    }

    /// <summary>Caller holds <see cref="AgentInstance.SinksLock"/>, so the size is queued between the
    /// output read before the resize and the output read after it. False when there is no cloud sink,
    /// which leaves no output to order against, or no size yet.</summary>
    static bool QueueSizeLocked(AgentInstance agent) {
        if (agent.CloudSink is not { } cloud || agent.CurrentCols == 0 || agent.CurrentRows == 0) return false;

        cloud.TryEnqueueSize(agent.CurrentCols, agent.CurrentRows);

        return true;
    }

    async Task SafeSendDimsAsync(AgentInstance agent) {
        // A shutdown detaches every client; nobody is left to re-lock to the size it would announce.
        if (_shutdownCts.IsCancellationRequested) return;

        try { await _server.SendTerminalDimensionsAsync(agent.Id, agent.CurrentCols, agent.CurrentRows); }
        catch (Exception ex) { ReportDimsSendFailed(ex, agent.Id); }
    }

    /// <summary>
    /// Min-clamp the one PTY to the smallest cols × rows across every attached viewer — the local
    /// clients (<see cref="AgentInstance.ClientDims"/>) <b>and</b> the server-aggregated web viewers
    /// (<see cref="AgentInstance.WebDims"/>) — so no surface's redraw is corrupted (tmux semantics).
    /// Recomputed on local attach/detach/resize and on a server-origin web resize. Caller
    /// holds <see cref="AgentInstance.SinksLock"/>; no-op when no viewer has a reported size.
    /// </summary>
    static void ClampPtyLocked(AgentInstance agent) {
        ushort c = 0, r = 0;

        foreach (var d in agent.ClientDims.Values) {
            if (c == 0 || d.Cols < c) c = d.Cols;
            if (r == 0 || d.Rows < r) r = d.Rows;
        }
        if (agent.WebDims is { } w) {
            if (c == 0 || w.Cols < c) c = w.Cols;
            if (r == 0 || w.Rows < r) r = w.Rows;
        }

        if (c > 0 && r > 0) {
            // Arm before Resize: a PTY can produce the redraw on another thread immediately.
            // All viewers (local, web, and a departing smaller viewer) share this path.
            agent.ActivityClock.NoteViewerInput();
            agent.Runtime.Resize(c, r);
            agent.CurrentCols = c;
            agent.CurrentRows = r;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Disable: session {SessionId} could not be marked where this daemon reads it")]
    partial void LogDisableMarkFailed(Exception ex, string sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Disable: this daemon may still hold local history of session {SessionId}: {Reason}")]
    partial void LogDisableHistoryLeft(string sessionId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The history deletions an earlier run left could not be finished")]
    partial void LogHistoryDeletionsUnfinished(Exception ex);
}
