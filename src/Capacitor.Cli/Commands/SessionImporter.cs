using System.Globalization;
using Capacitor.Cli.Recording;
using System.Collections.Frozen;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Recording.Capture;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.Transcripts;
using Capacitor.Cli.Harness.Cursor;
using Capacitor.Models.Transcripts.Harness.Claude;

namespace Capacitor.Cli.Commands;

/// <summary>
/// Encapsulates the core import logic for a single session transcript, with
/// interleaved agent lifecycle events at the correct chronological position.
/// </summary>
static class SessionImporter {
    // The redaction an import captures lines with, which a resumed import's replay projects each line through.
    static readonly LineCaptureDecider ImportCapture = ReplayCapture.With(TranscriptCapture.EncodeRecorded);

    /// <summary>
    /// Import a single session: send transcript batches with agent lifecycle
    /// events interleaved at the position where each agent first appears in
    /// <c>progress</c> / <c>agent_progress</c> entries.
    /// </summary>
    /// <param name="vendor">
    /// Stamped on every <see cref="TranscriptBatch"/> so the server's <c>INormalizerSelector</c>
    /// picks the matching normalizer. Codex rollouts have no <c>subagents/</c> sibling directory and
    /// no agent-progress markers, so the Claude agent walk is short-circuited for it; its collab
    /// subagents are discovered from the shared sessions tree by parent_thread_id and appended after
    /// the parent transcript.
    /// </param>
    /// <param name="canonical">Negotiates canonical delivery separately for the parent and each subagent.</param>
    /// <param name="startLine">
    /// The first parent line to send. A subagent referenced on either side of this boundary is
    /// replayed before its first unsent parent reference.
    /// </param>
    /// <param name="strict">
    /// A refused or undeliverable parent batch, subagent batch or subagent hook throws instead of being
    /// passed over. The parent watermark then stays short of the failed subagent, so the next resume replays it.
    /// A subagent whose transcript is missing, or that <paramref name="giveUpOnRefusal"/> lets go, is skipped with a
    /// <see cref="SubagentSkipped"/> instead: no retry would deliver it.
    /// </param>
    /// <param name="giveUpOnRefusal">
    /// Asked, in a strict import, each time the server refuses a subagent's lines as unparsable; true skips the
    /// subagent. Null never gives up.
    /// </param>
    /// <param name="ledger">Where a Codex subagent resumes from and records how far it was delivered, as its parent's
    /// import does.</param>
    /// <param name="redactionClock">Times each line's redaction; the system clock when null.</param>
    /// <param name="serverHeldThrough">The parent's last line the server held before this import. A usage is never
    /// restated for an event on it or before it, which the delivery that stored the event may have stamped already.</param>
    internal static async Task<ImportResult> ImportSessionAsync(
            HttpClient                 httpClient,
            string                     baseUrl,
            string                     transcriptPath,
            string                     sessionId,
            SessionMetadata            metadata,
            string?                    encodedCwd,
            TimeProvider               time,
            IProgress<ImportProgress>? progress   = null,
            HarnessId                  vendor     = HarnessId.Claude,
            IngestCapability?          canonical  = null,
            bool                       stopAtLoss = false,
            int                        startLine  = 0,
            bool                       strict     = false,
            TranscriptImportLedger?    ledger     = null,
            TimeProvider?              redactionClock = null,
            int                        serverHeldThrough = TranscriptImportLedger.NoLines,
            Func<string, bool>?        giveUpOnRefusal = null
        ) {
        if (!strict && !File.Exists(transcriptPath))
            return new(sessionId, [], 0);

        var cwd = metadata.Cwd ?? (encodedCwd is not null ? DecodeCwdFromDirName(encodedCwd) : null) ?? "";

        // Codex rollouts don't ship a subagents/ sibling directory and don't carry
        // agent-progress markers in-band, so the Claude-shaped agent walk is skipped — we
        // stream the rollout straight through the batch loop tagged as Codex, and pick
        // up collab subagent rollouts (parent_thread_id-linked) after the main transcript.
        var isCodex = vendor is HarnessId.Codex;

        await using var stream = new FileStream(transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var snapshotEnd = strict ? FindCompletePrefixEnd(stream) : (long?)null;
        var resumeFromLine = strict || startLine > 0 ? startLine : (int?)null;
        AgentLifecycleScan? scan = null;

        if (!isCodex) {
            using var scanReader = OpenReader(stream, snapshotEnd);
            scan = ScanAgentLifecycle(transcriptPath, scanReader, resumeFromLine);
            stream.Position = 0;
        }

        // A child can appear while the parent is scanned. Discover files against the captured prefix.
        var agentTranscripts = isCodex ? [] : DiscoverAgentTranscripts(transcriptPath);
        var agentPaths = agentTranscripts.ToDictionary(agent => agent.AgentId, agent => agent.Path, StringComparer.Ordinal);
        var positions = resumeFromLine is null ? scan?.FirstLineByAgent : scan?.ResumeLineByAgent;
        var agentsByLine = positions?.ToLookup(entry => entry.Value, entry => entry.Key);

        var sentAgents = new HashSet<string>(StringComparer.Ordinal);
        var agentIds   = new List<string>();
        var totalSent  = 0;
        var route      = await TranscriptPost.RouteAsync(
            canonical, vendor.VendorId, sessionId, agentId: null, transcriptPath, startLine, Timeout.InfiniteTimeSpan, ImportCapture, time, CancellationToken.None);
        route?.ServerHeldThrough(serverHeldThrough);

        // Read the main transcript line by line, batching and flushing as needed,
        // with agent lifecycle events inserted at the right positions.
        var batch = new TranscriptBatchBuffer();

        using var reader = OpenReader(stream, snapshotEnd);
        DateTimeOffset? endTimestamp = null;
        var lineIndex = 0;
        var held      = false;
        var hold      = ImportHold.Redaction;
        var children  = ledger is null ? null : new SubagentWatermarks(httpClient, baseUrl, time, ledger);
        // The first parent line no flushed batch covers, where the next import starts when an agent after it is held.
        var unsentFrom = startLine;

        while (await reader.ReadLineAsync() is { } line) {
            if (strict && line.Contains("\"timestamp\"", StringComparison.Ordinal) && ReadTimestamp(line) is { } timestamp)
                endTimestamp = timestamp;

            if (lineIndex < startLine) {
                lineIndex++;

                continue;
            }

            foreach (var agentId in agentsByLine?[lineIndex] ?? []) {
                // Claude writes a child's file before the parent references it, so one written since discovery is found here.
                if (!agentPaths.TryGetValue(agentId, out var agentPath) && strict && AgentTranscriptPath(transcriptPath, agentId) is var late && File.Exists(late))
                    agentPaths[agentId] = agentPath = late;

                if (agentPath is null) {
                    // A notification can name a shell task. Only Claude agent evidence requires a file.
                    if (strict && scan?.FirstLineByAgent.ContainsKey(agentId) == true && sentAgents.Add(agentId))
                        progress?.Report(new SubagentSkipped(sessionId, agentId, $"no transcript file for the subagent referenced at parent line {lineIndex + 1}"));

                    continue;
                }

                if (!batch.IsEmpty) await FlushAsync();
                if (!await SendClaudeAgentAsync(agentId, agentPath)) {
                    held = true;
                    break;
                }
            }

            if (held) break;

            if (!string.IsNullOrWhiteSpace(line)) {
                var captured = TranscriptCapture.EncodeRecorded(line, redactionClock ?? TimeProvider.System);
                if (captured.Loss is { } loss) {
                    if (loss.IsTransient()) {
                        if (!batch.IsEmpty) await FlushAsync();
                        progress?.Report(new CaptureLineHeld(sessionId, null, lineIndex));
                        held = true;
                        break;
                    }

                    progress?.Report(new CaptureLineLost(sessionId, null, lineIndex, loss));
                }
                var bytes = TranscriptBatchBuffer.SizeOf(captured.Line);
                // Even a full last batch stays buffered until the agents that follow the transcript land.
                if (batch.IsFull || !batch.Fits(bytes)) await FlushAsync();
                batch.Add(captured.Line, lineIndex, bytes);
            }

            lineIndex++;
        }

        if (held) return HeldAt(lineIndex);

        if (stream.Position < snapshotEnd)
            throw new IOException($"Transcript shortened during import: {transcriptPath}");

        var completeLines = strict ? lineIndex : CompleteLines(stream, lineIndex);

        // The agents that follow the transcript go before its last batch: once that batch lands the server holds the whole
        // parent, and the next import would skip them.
        if (!await SendTrailingAgentsAsync()) return HeldAt(unsentFrom);
        if (!batch.IsEmpty) await FlushAsync();

        return new ImportResult(sessionId, agentIds, totalSent, completeLines) {
            EndTimestamp = endTimestamp,
            TailDeferred = snapshotEnd is { } end && stream.Length > end,
        };

        ImportResult HeldAt(int line) => new(sessionId, agentIds, totalSent, line) { Hold = hold };

        async Task FlushAsync() {
            totalSent += await FlushBatchAsync(
                httpClient, baseUrl, sessionId, agentId: null, batch, vendor, route, failOnError: strict, stopAtLoss, progress, time);
            unsentFrom = lineIndex;
        }

        // False when a line of the agent's could not be redacted in time, or its watermark could not be read.
        async Task<bool> SendClaudeAgentAsync(string agentId, string agentPath) {
            if (await ChildStartAsync(agentId, agentPath) is not { } start) return false;

            try {
                await SendAgentLifecycle(httpClient, baseUrl, sessionId, agentId, scan?.AgentTypeByAgent.GetValueOrDefault(agentId),
                    scan?.SpawnCallByAgent.GetValueOrDefault(agentId), agentPath, cwd, transcriptPath, progress, time, canonical, stopAtLoss, strict,
                    redactionClock, strict ? giveUpOnRefusal : null, start.From, start.HeldThrough, children);
            } catch (CaptureLineHeldException) {
                return false;
            }

            sentAgents.Add(agentId);
            agentIds.Add(agentId);

            return true;
        }

        // False when the import holds: a line of an agent's could not be redacted in time, or a subagent's watermark could
        // not be read.
        async Task<bool> SendTrailingAgentsAsync() {
            foreach (var (agentId, agentPath) in agentTranscripts) {
                if (sentAgents.Contains(agentId)) continue;
                // A sidecar can become readable after a failed trailing upload. Its invocation
                // may already be on the server even though the child still needs delivery.
                if (scan?.DirectlyReferencedAgents.Contains(agentId) == true && positions?.ContainsKey(agentId) != true) continue;
                if (!await SendClaudeAgentAsync(agentId, agentPath)) return false;
            }

            // Codex collab subagents live in their own rollouts, linked by parent_thread_id, and carry
            // no in-band markers to interleave on. Every transitive descendant goes in as a direct
            // subagent of this root. No content goes out without an acknowledged subagent-start, and
            // no subagent-stop after a failed transcript; a re-import retries, since event ids are deterministic.
            if (!isCodex) return true;

            var codexSpawnCalls = CodexSubagentDiscovery.ReadSpawnCalls(transcriptPath);

            foreach (var sub in CodexSubagentDiscovery.EnumerateDescendantRollouts(transcriptPath, sessionId)) {
                // Before the start hook, so a read that fails leaves no child started without a stop. It holds the parent:
                // once the parent's last batch lands, the next import takes the session for loaded and skips the child.
                if (await ChildStartAsync(sub.ChildDashlessId, sub.FilePath) is not { } start) return false;

                switch ((await SendCodexDescendantAsync(httpClient, baseUrl, sessionId, sub, codexSpawnCalls, start.From, start.HeldThrough, strict,
                            progress, time, canonical, redactionClock, strict ? giveUpOnRefusal : null, children)).Delivery) {
                    case CodexDelivery.Held:      return false;
                    case CodexDelivery.Delivered: agentIds.Add(sub.ChildDashlessId); break;
                }
            }

            return true;
        }

        // Where a child resumes. A Claude child on a first import is sent whole; a Codex one asks even then, since a session
        // the server answered no line for may be one whose read failed. Null holds the import, when the server could not
        // say how much of the child it holds. A child a mark covers resends only its hooks. A child file that cannot be
        // read fails the import here, before its start hook, so no child is left started without a stop.
        async Task<(int? From, int HeldThrough)?> ChildStartAsync(string agentId, string agentPath) {
            if (children is null || !strict && !isCodex) return (0, TranscriptImportLedger.NoLines);

            try {
                return await children.StartLineAsync(sessionId, agentId, agentPath, repair: false, CancellationToken.None) is { } start
                    ? (start.From, start.HeldThrough)
                    : (null, TranscriptImportLedger.NoLines);
            } catch (HttpRequestException) {
                hold = ImportHold.AgentWatermark;

                return null;
            }
        }
    }

    /// <summary>How long ago a subagent's transcript must have last been written for the child-only pass to take it.
    /// Claude and Codex append to a running subagent's transcript at least every few seconds.</summary>
    internal static readonly TimeSpan ActiveChildWindow = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Child-only pass for a Claude or Codex session the server holds in full: each subagent is resumed past what the
    /// server holds for it, so one a first import failed to deliver, or one lost before resumes replayed subagents, is
    /// sent again. The parent is not touched. A subagent that cannot be delivered is reported as a
    /// <see cref="SubagentNotDelivered"/> and left for a later import; the others still go.
    /// </summary>
    /// <param name="codexDescendants">The session's Codex descendants, from <see cref="CodexSubagentDiscovery.IndexDescendants"/>.</param>
    /// <returns>How many subagents the server took lines of.</returns>
    internal static async Task<int> ImportChildrenAsync(
            HttpClient                                              httpClient,
            string                                                  baseUrl,
            string                                                  transcriptPath,
            string                                                  sessionId,
            SessionMetadata                                         metadata,
            string?                                                 encodedCwd,
            TimeProvider                                            time,
            HarnessId                                               vendor,
            IngestCapability?                                       canonical,
            SubagentWatermarks                                      children,
            Func<string, bool>?                                     giveUpOnRefusal,
            IReadOnlyList<CodexSubagentDiscovery.SubagentRollout>?  codexDescendants,
            IProgress<ImportProgress>?                              progress,
            CancellationToken                                       ct
        ) {
        var sent = 0;

        if (vendor is HarnessId.Codex) {
            IReadOnlyDictionary<string, string>? spawnCalls = null;

            foreach (var sub in codexDescendants ?? []) {
                await DeliverAsync(sub.ChildDashlessId, sub.FilePath, async start => {
                    spawnCalls ??= CodexSubagentDiscovery.ReadSpawnCalls(transcriptPath);
                    var (delivery, lines) = await SendCodexDescendantAsync(httpClient, baseUrl, sessionId, sub, spawnCalls, start.From,
                        start.HeldThrough, strict: true, progress, time, canonical, redactionClock: null, giveUpOnRefusal, children,
                        mayStop: () => !Active(sub.FilePath));

                    return delivery is CodexDelivery.Held ? throw new CaptureLineHeldException() : lines;
                });
            }

            return sent;
        }

        var cwd = metadata.Cwd ?? (encodedCwd is not null ? DecodeCwdFromDirName(encodedCwd) : null) ?? "";
        AgentLifecycleScan? scan = null;

        List<(string AgentId, string Path)> agents;
        try {
            agents = DiscoverAgentTranscripts(transcriptPath);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            progress?.Report(new SubagentsUnlisted(sessionId, e.Message));

            return 0;
        }

        foreach (var (agentId, agentPath) in agents) {
            await DeliverAsync(agentId, agentPath, async start => {
                scan ??= ScanAgentLifecycle(transcriptPath);
                return await SendAgentLifecycle(httpClient, baseUrl, sessionId, agentId, scan.AgentTypeByAgent.GetValueOrDefault(agentId),
                    scan.SpawnCallByAgent.GetValueOrDefault(agentId), agentPath, cwd, transcriptPath, progress, time, canonical,
                    stopAtLoss: false, strict: true, redactionClock: null, giveUpOnRefusal, start.From, start.HeldThrough, children,
                    mayStop: () => !Active(agentPath));
            });
        }

        return sent;

        // A subagent still running belongs to the live recorder: an imported stop would end it early. Checked again
        // before the stop, in case the child wrote while its lines went.
        bool Active(string agentPath) => time.GetUtcNow() - File.GetLastWriteTimeUtc(agentPath) < ActiveChildWindow;

        async Task DeliverAsync(string agentId, string agentPath, Func<ChildStart, Task<int>> send) {
            ct.ThrowIfCancellationRequested();
            try {
                if (Active(agentPath)) return;
                if (await children.StartLineAsync(sessionId, agentId, agentPath, repair: true, ct) is not { } start || Active(agentPath)) return;

                if (await send(start) > 0) sent++;
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                throw;
            } catch (CaptureLineHeldException) {
                progress?.Report(new SubagentNotDelivered(sessionId, agentId, "a line could not be redacted in time"));
            } catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or SessionDeletedException
                                                 or JsonException) {
                progress?.Report(new SubagentNotDelivered(sessionId, agentId, e.Message));
            }
        }
    }

    enum CodexDelivery { Delivered, Skipped, Held }

    /// <summary>
    /// Delivers one Codex descendant as a direct subagent of the root: start, transcript from <paramref name="startLine"/>
    /// (none when null), stop. No content goes out without an acknowledged subagent-start, and no subagent-stop after a
    /// failed transcript. A lenient delivery skips a child it fails; a strict one throws.
    /// </summary>
    static async Task<(CodexDelivery Delivery, int Lines)> SendCodexDescendantAsync(
            HttpClient                              httpClient,
            string                                  baseUrl,
            string                                  sessionId,
            CodexSubagentDiscovery.SubagentRollout  sub,
            IReadOnlyDictionary<string, string>     spawnCalls,
            int?                                    startLine,
            int                                     heldThrough,
            bool                                    strict,
            IProgress<ImportProgress>?              progress,
            TimeProvider                            time,
            IngestCapability?                       canonical,
            TimeProvider?                           redactionClock,
            Func<string, bool>?                     giveUpOnRefusal,
            SubagentWatermarks?                     children,
            Func<bool>?                             mayStop = null
        ) {
        var subType     = CodexSubagentDiscovery.AgentTypeFrom(sub.AgentPath, sub.AgentNickname);
        var subAgentId  = sub.ChildDashlessId;
        // A tracked child is marked only once its hooks are recorded, so they ask the server to say when they were not.
        var strictHooks = strict || children is not null;

        if (!await PostSubagentHookAsync(httpClient, baseUrl, "subagent-start",
                SubagentHookPayloads.Start(sessionId, subAgentId, subType, sub.FilePath,
                    CodexSubagentDiscovery.SpawnCallFor(spawnCalls, sub.AgentPath), strictHooks), time)) {
            if (strict) throw new HttpRequestException($"subagent-start for {subAgentId} failed");

            return (CodexDelivery.Skipped, 0);
        }

        progress?.Report(new SubagentStarted(subAgentId));

        var subLines  = 0;
        var complete  = new StrongBox<int>();
        var whole     = startLine is not null;
        // Taken before the lines are read: a record finished while its refused batch was posted must not count as given up.
        var completeBefore = giveUpOnRefusal is null ? 0 : SubagentWatermarks.CompleteLinesBefore(sub.FilePath);
        int? abandonAt = null;

        try {
            if (startLine is { } from)
                subLines = await SendTranscriptBatches(
                    httpClient, baseUrl, sessionId, sub.FilePath, subAgentId, from, time,
                    progress: progress, vendor: HarnessId.Codex, failOnError: true, completeLines: complete, canonical: canonical,
                    requireFile: strict, redactionClock: redactionClock, serverHeldThrough: heldThrough);
        } catch (CaptureLineHeldException) {
            // The lines before the held one landed; the next import resumes there.
            if (children is not null) await children.CheckpointAsync(sessionId, subAgentId, complete.Value, CancellationToken.None);

            return (CodexDelivery.Held, subLines);
        } catch (HttpRequestException) when (!strict) {
            return (CodexDelivery.Skipped, 0);
        } catch (TranscriptLinesRefusedException refused) when (GiveUpOnRefusedSubagent(sessionId, subAgentId, refused, giveUpOnRefusal, progress)) {
            whole     = false;
            abandonAt = Math.Min(refused.RefusedThrough, completeBefore);
            subLines  = 0;
        }

        progress?.Report(new SubagentFinished(subAgentId, subLines));
        if (mayStop?.Invoke() == false) return (CodexDelivery.Skipped, subLines);

        if (!await PostSubagentHookAsync(httpClient, baseUrl, "subagent-stop",
                SubagentHookPayloads.Stop(sessionId, subAgentId, subType, sub.FilePath, strictHooks), time)) {
            if (strict) throw new HttpRequestException($"subagent-stop for {subAgentId} failed");

            return (CodexDelivery.Skipped, subLines);
        }

        if (abandonAt is { } abandonedAt && children is not null) await children.AbandonAsync(sessionId, subAgentId, abandonedAt, CancellationToken.None);
        else if (whole && children is not null) await children.DeliveredAsync(sessionId, subAgentId, complete.Value, CancellationToken.None);

        return (CodexDelivery.Delivered, subLines);
    }

    /// <summary>True, after reporting the skip, when <paramref name="giveUp"/> lets the refused subagent go.</summary>
    static bool GiveUpOnRefusedSubagent(
            string sessionId, string agentId, TranscriptLinesRefusedException refused, Func<string, bool>? giveUp, IProgress<ImportProgress>? progress) {
        if (giveUp?.Invoke(agentId) != true) return false;

        progress?.Report(new SubagentSkipped(sessionId, agentId,
            $"the server refused its lines in {SubagentRefusalLedger.Limit} imports ({refused.Message})"));

        return true;
    }

    /// <summary>POSTs one subagent lifecycle hook; false on any failure so the caller can
    /// fail closed (skip content for an unregistered subagent) instead of streaming anyway.</summary>
    static async Task<bool> PostSubagentHookAsync(
            HttpClient httpClient, string baseUrl, string route, JsonObject payload, TimeProvider time) {
        try {
            using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp    = await httpClient.PostWithRetryAsync($"{baseUrl}/hooks/{route}", content, time);

            return resp.IsSuccessStatusCode;
        } catch {
            return false;
        }
    }

    /// <summary>
    /// Result of a single-pass transcript scan that resolves the interleave position and the
    /// subagent type for every agent referenced from the parent, and the Agent/Task call that
    /// spawned each agent the evidence ties to exactly one call.
    /// </summary>
    internal sealed record AgentLifecycleScan(
            Dictionary<string, int>     FirstLineByAgent,
            Dictionary<string, string?> AgentTypeByAgent,
            Dictionary<string, string>  SpawnCallByAgent,
            Dictionary<string, int>     ResumeLineByAgent,
            HashSet<string>             DirectlyReferencedAgents
        );

    /// <summary>
    /// Scan the main transcript once and return, per agent:
    /// 1. the first line index where the agent is referenced (via <c>agent_progress</c>,
    ///    <c>async_launched</c>, or foreground <c>toolUseResult.agentId</c>), used as the
    ///    interleave position;
    /// 2. the real subagent type pulled from the parent Task-tool invocation's
    ///    <c>input.subagent_type</c>, so canonical <c>SubagentStarted.AgentType</c> carries
    ///    "code-reviewer" / "general-purpose" / "Explore" instead of the generic "task".
    /// </summary>
    /// <remarks>
    /// An agent id may have no resolved type — e.g. compact agents, or transcripts
    /// we discover only by file with no observed parent invocation. In that case
    /// <see cref="SendAgentLifecycle"/> substitutes the literal <c>"task"</c> on the
    /// outgoing hook payload so the server still records a concrete AgentType.
    /// </remarks>
    // ReSharper disable once MemberCanBePrivate.Global
    public static Dictionary<string, int> ScanAgentProgressLines(string transcriptPath) =>
        ScanAgentLifecycle(transcriptPath).FirstLineByAgent;

    internal static AgentLifecycleScan ScanAgentLifecycle(string transcriptPath, int? resumeFromLine = null) {
        using var stream = new FileStream(transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = OpenReader(stream, resumeFromLine is null ? null : FindCompletePrefixEnd(stream));
        return ScanAgentLifecycle(transcriptPath, reader, resumeFromLine);
    }

    static AgentLifecycleScan ScanAgentLifecycle(string transcriptPath, TextReader reader, int? resumeFromLine) {
        var firstLine  = new Dictionary<string, int>(StringComparer.Ordinal);
        var agentTypes = new Dictionary<string, string?>(StringComparer.Ordinal);

        // Two-pass resolution in a single read: first collect tool_use_id → line
        // position AND tool_use_id → subagent_type from assistant messages invoking
        // Agent/Task, then resolve agentId from async_launched results and foreground
        // toolUseResult.agentId entries, carrying the subagent_type through.
        var toolUsePositions = new Dictionary<string, int>(StringComparer.Ordinal);
        var toolUseTypes     = new Dictionary<string, string?>(StringComparer.Ordinal);
        var links            = new List<(string AgentId, string CallId)>();
        var resumeLines      = new Dictionary<string, int>(StringComparer.Ordinal);
        var callResultLines  = new Dictionary<string, int>(StringComparer.Ordinal);

        var lineIndex = 0;
        try {
            while (reader.ReadLine() is { } line) {
                if (!string.IsNullOrWhiteSpace(line)) {
                    var recordResume = resumeFromLine is { } start && lineIndex >= start;
                    var referenced = TryExtractAgentReference(line, lineIndex, firstLine, toolUsePositions, toolUseTypes,
                        agentTypes, links, recordResume ? callResultLines : null);
                    if (recordResume && referenced is not null) resumeLines.TryAdd(referenced, lineIndex);
                }

                lineIndex++;
            }
        } catch (IOException) when (resumeFromLine is null) {
            // New imports retain the references already scanned and discover other agents from their files.
        }

        var directlyReferencedAgents = firstLine.Keys.ToHashSet(StringComparer.Ordinal);

        // The meta file Claude Code writes beside each subagent transcript names the call that
        // started it, which ties the agent to its call when the parent's result does not.
        foreach (var (toolUseId, agentId) in ClaudeSubagentFiles.Starts(transcriptPath, FrozenSet<string>.Empty))
            links.Add((agentId, toolUseId));

        var spawnCalls = SpawnCalls(links, toolUsePositions);

        foreach (var (agentId, callId) in spawnCalls) {
            var invocation = toolUsePositions[callId];
            firstLine.TryAdd(agentId, invocation);
            if (resumeFromLine is { } start && invocation >= start)
                RecordResumeLine(agentId, invocation);
            if (toolUseTypes.TryGetValue(callId, out var subagentType)) agentTypes.TryAdd(agentId, subagentType);

            // A result that only names the call still references the agent the call spawned.
            if (callResultLines.TryGetValue(callId, out var line)) RecordResumeLine(agentId, line);
        }

        if (resumeFromLine is { } watermark) {
            foreach (var (agentId, line) in firstLine) {
                if (line >= watermark) RecordResumeLine(agentId, line);
            }
        }

        return new AgentLifecycleScan(firstLine, agentTypes, spawnCalls, resumeLines, directlyReferencedAgents);

        void RecordResumeLine(string agentId, int line) {
            if (line < resumeLines.GetValueOrDefault(agentId, int.MaxValue)) resumeLines[agentId] = line;
        }
    }

    /// <summary>
    /// Each agent paired with the Agent/Task call this transcript holds for it, when every piece of
    /// evidence names that one call and the call names no other agent. Anything less stays
    /// unpaired: a wrong pairing would open one subagent's transcript from another's row.
    /// </summary>
    static Dictionary<string, string> SpawnCalls(List<(string AgentId, string CallId)> links, Dictionary<string, int> toolUsePositions) {
        // A link to a call this transcript does not hold still disagrees, so it is checked before that filter.
        var distinct = links.Distinct().ToList();
        var paired   = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var group in distinct.GroupBy(l => l.AgentId, StringComparer.Ordinal)) {
            var calls = group.Select(l => l.CallId).Distinct(StringComparer.Ordinal).ToList();
            if (calls.Count == 1 && toolUsePositions.ContainsKey(calls[0]) && distinct.Count(l => l.CallId == calls[0]) == 1)
                paired[group.Key] = calls[0];
        }

        return paired;
    }

    /// <summary>
    /// Parse a single JSONL line and record agent references from:
    /// 1. <c>progress</c> events with <c>data.type == "agent_progress"</c>
    /// 2. <c>assistant</c> messages with Agent/Task <c>tool_use</c> blocks (records tool_use_id → position)
    /// 3. <c>result</c> events with <c>tool_result.status == "async_launched"</c> (resolves agentId via tool_use position)
    /// 4. <c>user</c> events with <c>toolUseResult.agentId</c> (foreground agent completions)
    /// </summary>
    static string? TryExtractAgentReference(
            string                      line,
            int                         lineIndex,
            Dictionary<string, int>     result,
            Dictionary<string, int>     toolUsePositions,
            Dictionary<string, string?> toolUseTypes,
            Dictionary<string, string?> agentTypes,
            List<(string AgentId, string CallId)> links,
            Dictionary<string, int>?    callResultLines
        ) {
        try {
            using var doc  = JsonDocument.Parse(line);
            var       root = doc.RootElement;
            var       type = root.Str("type");

            switch (type) {
                case "progress":
                    return TryExtractFromAgentProgress(root, lineIndex, result);
                case "assistant":
                    TryExtractAgentToolUsePositions(root, lineIndex, toolUsePositions, toolUseTypes);

                    break;
                case "result":
                    return TryExtractFromAsyncLaunched(root, lineIndex, result, toolUsePositions, toolUseTypes, agentTypes, links);
                case "user":
                    if (callResultLines is not null) RecordAgentCallResults(root, lineIndex, toolUsePositions, callResultLines);

                    return TryExtractFromToolUseResult(root, lineIndex, result, toolUsePositions, toolUseTypes, agentTypes, links)
                        ?? (callResultLines is null ? null : NotifiedAgent(root, lineIndex, result, toolUsePositions, callResultLines));
            }
        } catch (JsonException) {
        }

        return null;
    }

    /// <summary>
    /// The sender of an agent message or the agent named in a task notification.
    /// A notice's call id also identifies a child linked through its invocation.
    /// </summary>
    static string? NotifiedAgent(
            JsonElement root, int lineIndex, Dictionary<string, int> agents,
            Dictionary<string, int> toolUsePositions, Dictionary<string, int> callResultLines) {
        if (root.Obj("message")?.Str("content") is not { } text) return null;
        if (AgentMessageParser.TryParse(text, out var message)) return message.From;
        if (!TaskNotificationParser.TryParse(text, out var notice)) return null;

        if (notice.ToolUseId is { } callId && toolUsePositions.ContainsKey(callId))
            callResultLines.TryAdd(callId, lineIndex);

        if (notice.TaskId is { } agentId && TaskNotificationParser.AgentName(notice) is not null)
            agents.TryAdd(agentId, lineIndex);

        return notice.TaskId;
    }

    /// <summary>The lines holding a <c>tool_result</c> for an Agent/Task call, keyed by the call id.</summary>
    static void RecordAgentCallResults(
            JsonElement root, int lineIndex, Dictionary<string, int> toolUsePositions, Dictionary<string, int> callResultLines) {
        if (root.Obj("message")?.Arr("content") is not { } content) return;

        foreach (var block in content.EnumerateArray()) {
            if (block.Str("type") != "tool_result" || block.Str("tool_use_id") is not { } callId || !toolUsePositions.ContainsKey(callId))
                continue;

            callResultLines.TryAdd(callId, lineIndex);
        }
    }

    /// <summary>
    /// Extract agentId from <c>progress</c> events with <c>data.type == "agent_progress"</c>.
    /// </summary>
    static string? TryExtractFromAgentProgress(JsonElement root, int lineIndex, Dictionary<string, int> result) {
        var data = root.Obj("data");

        if (data?.Str("type") != "agent_progress")
            return null;

        var agentId = data.Value.Str("agentId");

        if (agentId is not null)
            result.TryAdd(agentId, lineIndex);

        return agentId;
    }

    /// <summary>
    /// Extract tool_use positions and the real <c>subagent_type</c> argument from
    /// <c>assistant</c> messages that invoke Agent/Task tools. Records
    /// tool_use_id → line index for later resolution by async_launched results,
    /// and tool_use_id → subagent_type so the resolved agent carries the real
    /// type (e.g. "code-reviewer") instead of the generic "task".
    /// </summary>
    static void TryExtractAgentToolUsePositions(
            JsonElement                 root,
            int                         lineIndex,
            Dictionary<string, int>     toolUsePositions,
            Dictionary<string, string?> toolUseTypes
        ) {
        var content = root.Obj("message")?.Arr("content") ?? root.Arr("content");

        if (content is not { } arr)
            return;

        foreach (var block in arr.EnumerateArray()) {
            if (block.Str("type") != "tool_use"
             || block.Str("name") is not ("Agent" or "Task")
             || block.Str("id") is not { } toolUseId)
                continue;

            toolUsePositions.TryAdd(toolUseId, lineIndex);

            var subagentType = block.Obj("input")?.Str("subagent_type");
            toolUseTypes.TryAdd(toolUseId, subagentType);
        }
    }

    /// <summary>
    /// Extract agentId from <c>result</c> events with <c>tool_result.status == "async_launched"</c>.
    /// Uses the tool_use position (from the assistant message) as the interleave point if available,
    /// otherwise falls back to the result's own line position.
    /// </summary>
    static string? TryExtractFromAsyncLaunched(
            JsonElement                 root,
            int                         lineIndex,
            Dictionary<string, int>     result,
            Dictionary<string, int>     toolUsePositions,
            Dictionary<string, string?> toolUseTypes,
            Dictionary<string, string?> agentTypes,
            List<(string AgentId, string CallId)> links
        ) {
        var tr = root.Obj("tool_result");

        if (tr?.Str("status") != "async_launched")
            return null;

        var agentId = tr.Value.Str("agentId") ?? tr.Value.Str("agent_id");

        if (agentId is null)
            return null;

        var toolUseId = root.Str("tool_use_id");

        if (toolUseId is not null) links.Add((agentId, toolUseId));

        // Always try to propagate subagent_type — an earlier agent_progress reference
        // may already have locked in FirstLineByAgent, but this can still be our first
        // chance to learn the real type from the parent Task invocation.
        if (toolUseId is not null && toolUseTypes.TryGetValue(toolUseId, out var subagentType))
            agentTypes.TryAdd(agentId, subagentType);

        if (result.ContainsKey(agentId))
            return agentId;

        // Prefer the tool_use position (where the agent was invoked) over the result position
        var position = toolUseId is not null && toolUsePositions.TryGetValue(toolUseId, out var toolUsePos)
            ? toolUsePos
            : lineIndex;

        result[agentId] = position;

        return agentId;
    }

    /// <summary>
    /// Extract agentId from <c>user</c> events where <c>toolUseResult.agentId</c> is present
    /// (foreground/synchronous agent completions). Resolves the interleave position via the
    /// tool_use_id from the message content, falling back to the result's own line position.
    /// </summary>
    static string? TryExtractFromToolUseResult(
            JsonElement                 root,
            int                         lineIndex,
            Dictionary<string, int>     result,
            Dictionary<string, int>     toolUsePositions,
            Dictionary<string, string?> toolUseTypes,
            Dictionary<string, string?> agentTypes,
            List<(string AgentId, string CallId)> links
        ) {
        var tur = root.Obj("toolUseResult");

        var agentId = tur?.Str("agentId") ?? tur?.Str("agent_id");

        if (agentId is null)
            return null;

        var alreadyPositioned = result.ContainsKey(agentId);

        // Find tool_use_id from message.content[].tool_use_id to resolve invocation
        // position and propagate the parent invocation's subagent_type. Always try
        // to propagate the type — an earlier agent_progress reference may have
        // already locked in FirstLineByAgent, but the parent invocation's type
        // might still be resolvable here.
        var position = lineIndex;

        if (root.Obj("message")?.Arr("content") is { } content) {
            foreach (var block in content.EnumerateArray()) {
                if (block.Str("type") != "tool_result"
                 || block.Str("tool_use_id") is not { } toolUseId)
                    continue;

                links.Add((agentId, toolUseId));

                if (!alreadyPositioned && toolUsePositions.TryGetValue(toolUseId, out var toolUsePos))
                    position = toolUsePos;

                if (toolUseTypes.TryGetValue(toolUseId, out var subagentType))
                    agentTypes.TryAdd(agentId, subagentType);

                break;
            }
        }

        if (alreadyPositioned)
            return agentId;

        result[agentId] = position;

        return agentId;
    }

    /// <summary>
    /// Send the full agent lifecycle for one agent: subagent-start → transcript → subagent-stop.
    /// </summary>
    /// <param name="agentType">
    /// The real subagent type pulled from the parent Task-tool invocation's
    /// <c>input.subagent_type</c> (e.g. "code-reviewer", "general-purpose", "Explore").
    /// Falls back to "task" when unknown — typically compact agents and transcripts
    /// discovered without a parent invocation.
    /// </param>
    static async Task<int> SendAgentLifecycle(
            HttpClient                 httpClient,
            string                     baseUrl,
            string                     sessionId,
            string                     agentId,
            string?                    agentType,
            string?                    spawnCallId,
            string                     agentPath,
            string                     cwd,
            string                     sessionTranscriptPath,
            IProgress<ImportProgress>? progress,
            TimeProvider               time,
            IngestCapability?          canonical,
            bool                       stopAtLoss,
            bool                       strict,
            TimeProvider?              redactionClock,
            Func<string, bool>?        giveUpOnRefusal,
            int?                       startLine   = 0,
            int                        heldThrough = TranscriptImportLedger.NoLines,
            SubagentWatermarks?        children    = null,
            Func<bool>?                mayStop     = null
        ) {
        var resolvedAgentType = agentType ?? "task";
        // A tracked child is marked only once its hooks are recorded, so they ask the server to say when they were not.
        var strictHooks = strict || children is not null;

        var agentStartHook = new JsonObject {
            ["session_id"]      = sessionId,
            ["transcript_path"] = sessionTranscriptPath,
            ["cwd"]             = cwd,
            ["hook_event_name"] = "subagent_start",
            ["agent_id"]        = agentId,
            ["agent_type"]      = resolvedAgentType
        };

        // Names the call that started the agent, so the server can seat the start at it and link the two.
        if (spawnCallId is not null) agentStartHook["spawn_call_id"] = spawnCallId;
        // Without it the server answers 200 for a lifecycle write it failed to record.
        if (strictHooks) agentStartHook["strict"] = true;

        var started = await PostSubagentHookAsync(httpClient, baseUrl, "subagent-start", agentStartHook, time);
        if (!started && strict) throw new HttpRequestException($"subagent-start for {agentId} failed");

        progress?.Report(new SubagentStarted(agentId));
        var agentLines = 0;
        var complete   = new StrongBox<int>();
        var dropped    = false;
        int? abandonAt = null;
        var observed   = new ObservedProgress(progress, e => dropped |= e is BatchDropped d && d.AgentId == agentId);
        // A tracked child stops at its first lost batch: a later one would move its watermark past the hole, and the
        // child-only pass resumes from that watermark. Its batches ask the server to refuse lines it could not store,
        // which it otherwise answers 200 for. Its stop waits for the pass that delivers the rest.
        var stopAtChildLoss = !strict && !stopAtLoss && children is not null;
        // Taken before the lines are read: a record finished while its refused batch was posted must not count as given up.
        var completeBefore = giveUpOnRefusal is null ? 0 : SubagentWatermarks.CompleteLinesBefore(agentPath);

        try {
            if (startLine is { } from)
                agentLines = await SendTranscriptBatches(
                    httpClient, baseUrl, sessionId, agentPath, agentId, startLine: from, time: time,
                    progress: observed, failOnError: strict || stopAtChildLoss, canonical: canonical, stopAtLoss: stopAtLoss,
                    requireFile: strict, completeLines: complete, redactionClock: redactionClock, serverHeldThrough: heldThrough);
        } catch (TranscriptLinesRefusedException refused) when (GiveUpOnRefusedSubagent(sessionId, agentId, refused, giveUpOnRefusal, progress)) {
            dropped   = true;
            abandonAt = Math.Min(refused.RefusedThrough, completeBefore);
        } catch (HttpRequestException e) when (stopAtChildLoss) {
            progress?.Report(new SubagentNotDelivered(sessionId, agentId, e.Message));
            progress?.Report(new SubagentFinished(agentId, agentLines));

            return agentLines;
        }

        progress?.Report(new SubagentFinished(agentId, agentLines));
        if (mayStop?.Invoke() == false) return agentLines;

        var agentStopHook = new JsonObject {
            ["session_id"]             = sessionId,
            ["transcript_path"]        = sessionTranscriptPath,
            ["cwd"]                    = cwd,
            ["hook_event_name"]        = "subagent_stop",
            ["agent_id"]               = agentId,
            ["agent_type"]             = resolvedAgentType,
            ["stop_hook_active"]       = false,
            ["agent_transcript_path"]  = agentPath,
            ["last_assistant_message"] = ""
        };
        if (strictHooks) agentStopHook["strict"] = true;

        if (!await PostSubagentHookAsync(httpClient, baseUrl, "subagent-stop", agentStopHook, time)) {
            if (strict) throw new HttpRequestException($"subagent-stop for {agentId} failed");

            return agentLines;
        }

        // A lifecycle hook that failed stays retryable: nothing is marked until both landed.
        if (abandonAt is { } abandonedAt && children is not null) await children.AbandonAsync(sessionId, agentId, abandonedAt, CancellationToken.None);
        else if (started && startLine is not null && !dropped && children is not null)
            await children.DeliveredAsync(sessionId, agentId, complete.Value, CancellationToken.None);

        return agentLines;
    }

    /// <summary>Passes every event on, letting the caller watch them go by.</summary>
    sealed class ObservedProgress(IProgress<ImportProgress>? inner, Action<ImportProgress> watch) : IProgress<ImportProgress> {
        public void Report(ImportProgress value) {
            watch(value);
            inner?.Report(value);
        }
    }

    /// <summary>
    /// Send a file's transcript lines (main or agent) in batches; <see cref="TranscriptBatchBuffer"/>
    /// says when one closes. A line over the byte budget cannot be split, so it is reported as a
    /// <see cref="LineSkipped"/> and left out rather than posted in a batch the server would refuse.
    /// </summary>
    /// <param name="vendor">
    /// Stamped on the outgoing <see cref="TranscriptBatch"/> so the server picks the matching
    /// normalizer.
    /// </param>
    /// <param name="failOnError">
    /// A refused or undeliverable batch throws instead of being reported as a <see cref="BatchDropped"/>
    /// and passed over.
    /// </param>
    /// <param name="abortDelivery">
    /// Checked immediately before and after every batch POST, the first and the last included; a trip
    /// throws <see cref="TranscriptDeliveryAbortedException"/> so nothing further is posted. Cursor's
    /// live rewrite guard can quarantine a session while a batch is in flight, and the post-POST check
    /// is what catches a marker written during the only batch of a short transcript. Keep it cheap: a
    /// marker check over an already-resolved identity, not a correlator run per batch.
    /// </param>
    /// <param name="completeLines">Receives <see cref="CompleteLines"/> for the read, or the index of a held line.</param>
    /// <param name="canonical">Asked whether the server takes canonical batches; null sends raw lines.</param>
    /// <param name="sentCanonical">Receives whether every batch went on the canonical route.</param>
    /// <param name="stopAtLoss">A batch the server does not take ends delivery with
    /// <see cref="TranscriptDeliveryAbortedException"/>, while normalization stays lenient: a later batch would move the
    /// server's watermark past the lost lines, and the next import resumes from the watermark.</param>
    /// <param name="redactionClock">Times each line's redaction; the system clock when null.</param>
    /// <param name="serverHeldThrough">The stream's last line the server held before this read. A usage is never restated
    /// for an event on it or before it, which the delivery that stored the event may have stamped already.</param>
    /// <exception cref="CaptureLineHeldException">A line could not be redacted in time; the lines before it were sent.</exception>
    internal static async Task<int> SendTranscriptBatches(
            HttpClient                 httpClient,
            string                     baseUrl,
            string                     sessionId,
            string                     filePath,
            string?                    agentId,
            int                        startLine,
            TimeProvider               time,
            IProgress<ImportProgress>? progress          = null,
            HarnessId                  vendor            = HarnessId.Claude,
            int                        lineNumberOffset  = 0,
            Func<int, int?>?           lineNumberFor     = null,
            bool                       failOnError       = false,
            Func<bool>?                abortDelivery     = null,
            StrongBox<int>?            completeLines     = null,
            TranscriptImportFingerprint? fingerprint    = null,
            IngestCapability?          canonical         = null,
            bool                       stopAtLoss        = false,
            bool                       requireFile       = false,
            StrongBox<bool>?           sentCanonical     = null,
            TimeProvider?              redactionClock    = null,
            int                        serverHeldThrough = TranscriptImportLedger.NoLines
        ) {
        if (!requireFile && !File.Exists(filePath)) return 0;

        var totalSent = 0;
        var batch     = new TranscriptBatchBuffer();
        var route     = await TranscriptPost.RouteAsync(
            canonical, vendor.VendorId, sessionId, agentId, filePath, startLine, Timeout.InfiniteTimeSpan, ImportCapture, time, CancellationToken.None);
        route?.ServerHeldThrough(serverHeldThrough);

        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var       reader = new StreamReader(stream);

        var lineIndex = 0;

        while (await reader.ReadLineAsync() is { } line) {
            fingerprint?.Add(line);
            if (lineIndex < startLine) {
                lineIndex++;

                continue;
            }

            // A null number leaves the line out.
            if (!string.IsNullOrWhiteSpace(line)
             && (lineNumberFor is null ? checked(lineIndex + lineNumberOffset) : lineNumberFor(lineIndex)) is { } lineNumber) {
                var captured   = TranscriptCapture.EncodeRecorded(line, redactionClock ?? TimeProvider.System);
                var bytes      = TranscriptBatchBuffer.SizeOf(captured.Line);

                if (captured.Loss is { } loss) {
                    if (loss.IsTransient()) {
                        if (!batch.IsEmpty) await FlushAsync();
                        completeLines?.Value = lineIndex;
                        progress?.Report(new CaptureLineHeld(sessionId, agentId, lineNumber));

                        throw new CaptureLineHeldException();
                    }

                    progress?.Report(new CaptureLineLost(sessionId, agentId, lineNumber, loss));
                }
                if (!batch.Fits(bytes)) await FlushAsync();
                batch.Add(captured.Line, lineNumber, bytes);
                if (batch.IsFull) await FlushAsync();
            }

            lineIndex++;
        }

        var complete = CompleteLines(stream, lineIndex);
        completeLines?.Value = complete;
        fingerprint?.Complete(complete);

        if (!batch.IsEmpty) await FlushAsync();

        sentCanonical?.Value = route is { Active: true };

        return totalSent;

        async Task FlushAsync() {
            if (abortDelivery?.Invoke() == true) throw new TranscriptDeliveryAbortedException();

            totalSent += await FlushBatchAsync(httpClient, baseUrl, sessionId, agentId, batch, vendor, route, failOnError, stopAtLoss, progress, time);

            if (abortDelivery?.Invoke() == true) throw new TranscriptDeliveryAbortedException();
        }
    }

    /// <summary>
    /// Thrown by <see cref="SendTranscriptBatches"/> when its <c>abortDelivery</c> predicate trips, or
    /// when the server blocks a Cursor batch at a gap (409). Distinct from a generic send failure so
    /// Cursor's best-effort session-end (see <see cref="CursorImportSource.ImportSessionAsync"/>) can
    /// catch it ahead of a broader catch-all.
    /// </summary>
    internal sealed class TranscriptDeliveryAbortedException : Exception;

    /// <summary>
    /// POSTs the buffered lines, empties the buffer and returns how many lines it held. A strict caller
    /// gets a refusal or transport failure as an exception naming the line range; a lenient one gets it
    /// reported as a <see cref="BatchDropped"/> and keeps going, with the lines still counted as posted.
    /// </summary>
    static async Task<int> FlushBatchAsync(
            HttpClient                 httpClient,
            string                     baseUrl,
            string                     sessionId,
            string?                    agentId,
            TranscriptBatchBuffer      batch,
            HarnessId                  vendor,
            CanonicalRoute?            route,
            bool                       failOnError,
            bool                       stopAtLoss,
            IProgress<ImportProgress>? progress,
            TimeProvider               time
        ) {
        var payload = new TranscriptBatch {
            SessionId   = sessionId,
            AgentId     = agentId,
            Lines       = [.. batch.Lines],
            LineNumbers = [.. batch.LineNumbers],
            // Claude stays absent on the wire: an older server reads a missing vendor as Claude,
            // and the tag is what selects any other normalizer.
            Vendor = vendor is HarnessId.Claude ? null : vendor.VendorId,
            // The server reports a normalization failure as non-2xx only for a strict batch.
            Strict = failOnError
        };

        var        first = batch.FirstLineNumber;
        var        last  = batch.LastLineNumber;
        string?    loss;
        Exception? cause   = null;
        var        refused = false;

        try {
            using var resp = await TranscriptPost.SendAsync(httpClient, baseUrl, payload, route, time, mayAttempt: null, CancellationToken.None);

            // A blocked Cursor batch leaves the server's watermark at the gap; any later batch would
            // move it past the blocked lines, and the next import resumes from the watermark.
            if (vendor is HarnessId.Cursor && resp.StatusCode is HttpStatusCode.Conflict) {
                // The server accepted every line before its next_line_number.
                var blockedAt = BlockedAt(await resp.Content.ReadAsStringAsync(), batch.LineNumbers);
                if (blockedAt > first) progress?.Report(new BatchFlushed(agentId, batch.LineNumbers.Count(n => n < blockedAt)));
                progress?.Report(new BatchDropped(sessionId, agentId, blockedAt, last, "HTTP 409: the server blocked this batch at a gap"));
                throw new TranscriptDeliveryAbortedException();
            }

            loss = resp.IsSuccessStatusCode ? null : $"HTTP {(int)resp.StatusCode}";
            if (failOnError && resp.StatusCode is HttpStatusCode.InternalServerError) refused = await RefusedLinesAsync(resp);
        } catch (HttpRequestException ex) {
            loss  = ex.Message;
            cause = ex;
        }

        if (loss is not null) {
            // Not stored, so the route's projection has run past what the server holds.
            route?.FallBack();

            if (refused) throw new TranscriptLinesRefusedException($"transcript batch lines {first + 1}-{last + 1} refused: {loss}", last + 1);
            if (failOnError) throw new HttpRequestException($"transcript batch lines {first + 1}-{last + 1} failed: {loss}", cause);

            progress?.Report(new BatchDropped(sessionId, agentId, first, last, loss));
            if (stopAtLoss) throw new TranscriptDeliveryAbortedException();
        }

        var flushed = batch.Count;
        progress?.Report(new BatchFlushed(agentId, flushed));
        batch.Clear();

        return flushed;
    }

    /// <summary>A strict batch the server answered with lines it could not store, which sending it again does not change.</summary>
    /// <param name="RefusedThrough">The line after the refused batch: what the refusal covered, the lines after it unsent.</param>
    internal sealed class TranscriptLinesRefusedException(string message, int RefusedThrough) : HttpRequestException(message) {
        public int RefusedThrough { get; } = RefusedThrough;
    }

    /// <summary>True when the answer names lines the server failed to store, not a server that failed to answer.</summary>
    static async Task<bool> RefusedLinesAsync(HttpResponseMessage resp) {
        try {
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return doc.RootElement.ValueKind is JsonValueKind.Object && doc.RootElement.Num("failed") > 0;
        } catch (Exception e) when (e is JsonException or HttpRequestException or InvalidOperationException) {
            return false;
        }
    }

    /// <summary>The first posted line a 409 left unaccepted, or the batch's first line when the body
    /// does not name one inside the batch. A blank source line is never posted, so the server's
    /// frontier can name one; the drop starts at the next line that was sent.</summary>
    static int BlockedAt(string body, IReadOnlyList<int> lineNumbers) {
        var first = lineNumbers[0];

        try {
            var next = JsonSerializer.Deserialize(body, CapacitorJsonContext.Default.TranscriptBatchAck).NextLineNumber;
            return next > first && next <= lineNumbers[^1] ? lineNumbers.First(n => n >= next) : first;
        } catch (JsonException) {
            return first;
        }
    }

    static StreamReader OpenReader(FileStream stream, long? end) =>
        new(end is { } length ? new LengthLimitedReadStream(stream, length) : stream, leaveOpen: true);

    // Sample the length once, then find the last delimiter within that bound.
    // Both passes read exactly that prefix, even when a partial record is completed concurrently.
    static long FindCompletePrefixEnd(FileStream stream) {
        Span<byte> buffer = stackalloc byte[4096];
        var end = stream.Length;

        while (end > 0) {
            var count = (int)Math.Min(end, buffer.Length);
            var start = end - count;
            stream.Position = start;
            stream.ReadExactly(buffer[..count]);
            var newline = buffer[..count].LastIndexOfAny((byte)'\n', (byte)'\r');
            if (newline >= 0) {
                stream.Position = 0;
                return start + newline + 1;
            }

            end = start;
        }

        stream.Position = 0;
        return 0;
    }

    static DateTimeOffset? ReadTimestamp(string line) {
        try {
            using var doc = JsonDocument.Parse(line);
            return DateTimeOffset.TryParse(doc.RootElement.Str("timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp) ? timestamp : null;
        } catch (JsonException) {
            return null;
        }
    }

    /// <summary>
    /// The lines a read that just reached end of file consumed, not counting a last line no newline has
    /// ended yet: the agent may still be writing it, so it is not delivered for good.
    /// </summary>
    static int CompleteLines(FileStream stream, int linesRead) {
        try {
            var end = stream.Position;
            if (end == 0 || linesRead == 0) return 0;

            stream.Position = end - 1;

            return stream.ReadByte() is '\n' or '\r' ? linesRead : linesRead - 1;
        } catch (IOException) {
            return 0;
        }
    }

    /// <summary>
    /// Discover agent transcript files in the subagents/ directory alongside the session transcript.
    /// </summary>
    static string AgentTranscriptPath(string sessionTranscriptPath, string agentId) =>
        Path.Combine(Path.ChangeExtension(sessionTranscriptPath, null), "subagents", $"agent-{agentId}.jsonl");

    internal static List<(string AgentId, string Path)> DiscoverAgentTranscripts(string sessionTranscriptPath) {
        var results      = new List<(string, string)>();
        var sessionDir   = Path.ChangeExtension(sessionTranscriptPath, null);
        var subagentsDir = Path.Combine(sessionDir, "subagents");

        if (!Directory.Exists(subagentsDir)) {
            return results;
        }

        results.AddRange(
            from agentFile in Directory.GetFiles(subagentsDir, "agent-*.jsonl")
            let fileName = Path.GetFileNameWithoutExtension(agentFile)
            where fileName.StartsWith("agent-")
            let agentId = fileName["agent-".Length..]
            select (agentId, agentFile)
        );

        return results;
    }

    /// <summary>
    /// Count the lines from <paramref name="startLine"/> (inclusive) to EOF that
    /// <see cref="SendTranscriptBatches"/> / <see cref="ImportSessionAsync"/> will actually
    /// POST for the main transcript: non-blank and within the batch byte budget.
    /// This is the denominator for the per-session import progress bar: the sum of
    /// every <see cref="BatchFlushed"/> with a null <c>AgentId</c> equals this count.
    /// Best-effort — returns 0 on a missing file or any I/O error, which callers
    /// treat as "total unknown" (the bar stays indeterminate).
    /// </summary>
    internal static int CountSendableLines(string filePath, int startLine = 0) {
        if (!File.Exists(filePath)) return 0;

        try {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);

            var count     = 0;
            var lineIndex = 0;

            while (reader.ReadLine() is { } line) {
                if (lineIndex >= startLine && !string.IsNullOrWhiteSpace(line)) count++;

                lineIndex++;
            }

            return count;
        } catch {
            return 0;
        }
    }

    internal static string? DecodeCwdFromDirName(string encodedCwd) {
        // Encoded cwd has / replaced with - (e.g., -Users-alexey-dev-myproject)
        // Reverse: replace leading - with /, then interior - with /
        return string.IsNullOrEmpty(encodedCwd) ? null : encodedCwd.Replace('-', '/');
    }
}

/// <param name="CompleteLines">How many of the main transcript's lines the read covered, a last line still
/// being written aside.</param>
public record ImportResult(string SessionId, List<string> AgentIds, int LinesSent, int CompleteLines = 0) {
    internal DateTimeOffset? EndTimestamp { get; init; }
    internal bool TailDeferred { get; init; }

    /// <summary>Why the import stopped short, when it did; the next one starts the main transcript at
    /// <see cref="CompleteLines"/>.</summary>
    internal ImportHold? Hold { get; init; }

    internal bool Held => Hold is not null;
}
