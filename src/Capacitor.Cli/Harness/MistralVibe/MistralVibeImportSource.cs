using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.MistralVibe;
using Capacitor.Cli.Recording.Harness.MistralVibe;

namespace Capacitor.Cli.Harness.MistralVibe;

/// <summary>
/// Discover + classify + import historical Mistral Vibe sessions from <c>~/.vibe/logs/session</c>.
/// Two on-disk shapes converge on one import: a legacy <c>session_&lt;ts&gt;/messages.jsonl</c> is sent
/// line-for-line, and a unified <c>unified/&lt;id&gt;/</c> directory is flattened by
/// <see cref="MistralVibeUnifiedStore"/> into the same ordered line stream before sending. Either way
/// the raw lines are POSTed with <c>vendor: mistral-vibe</c>, and the SERVER's Vibe normalizer turns them into
/// canonical events — the client-side projection
/// (<see cref="Capacitor.Models.Transcripts.Harness.MistralVibe.MistralVibeTranscriptEvents"/>) is for
/// local display, not ingestion. A subagent is its own <c>child-&lt;hex&gt;</c> directory beside its
/// parent's, imported through the session its spawning call or its own store ties it to.
///
/// <para><b>Certification note:</b> session-id/cwd field names in <c>meta.json</c> and the unified
/// line shape are reconstructed from documentation; confirm against a real <c>vibe</c> install.
/// </para>
/// </summary>
/// <param name="detectRepository">The repository a session's cwd belongs to, without PR detection: an
/// imported session is historical, and today's open PR is not the one it worked on.</param>
internal sealed class MistralVibeImportSource(
        MistralVibePaths paths, Func<string, Task<RepositoryPayload?>> detectRepository, TimeProvider time) : IImportSource {
    readonly string _sessionLogsDir = paths.SessionLogsDir;

    readonly Lazy<ILookup<string, MistralVibeSubagent>> _childrenBySession = new(() => MistralVibeSubagentFinder.BySession(paths.UnifiedDir));

    const string FormatKey = "Format";
    const string DirKey    = "Dir";

    public HarnessId Vendor => HarnessId.MistralVibe;
    public bool IsAvailable => Directory.Exists(_sessionLogsDir);
    public bool SupportsTitleGeneration => false; // the server computes a fallback title at session-end
    public bool AttachesChildContentOnReplay => true; // subagents are resent on every replay

    public Task<IReadOnlyList<DiscoveredSession>> DiscoverAsync(DiscoveryFilters filters, CancellationToken ct) {
        var sessionFilter = filters.FilterSession is { } sf ? ImportCommand.NormalizeGuid(sf) : null;
        var normalizedCwd = filters.FilterCwd is { } fc ? ImportPaths.NormalizeForComparison(fc) : null;
        var sinceUtc      = filters.Since is { } since
            ? new DateTimeOffset(since.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), TimeSpan.Zero)
            : (DateTimeOffset?)null;

        var result = new List<DiscoveredSession>();
        var seen   = new HashSet<string>(StringComparer.Ordinal);

        if (!Directory.Exists(_sessionLogsDir)) return Task.FromResult<IReadOnlyList<DiscoveredSession>>(result);

        foreach (var (dir, format) in EnumerateSessionDirs(ct)) {
            ct.ThrowIfCancellationRequested();
            try {
                var (sessionId, cwd, firstTs) = ReadMeta(dir, format);
                if (sessionId is null || !Guid.TryParse(sessionId, out _)) continue;

                var dashless = sessionId.Replace("-", "");
                if (!seen.Add(dashless)) continue;
                if (sessionFilter is not null && !string.Equals(dashless, sessionFilter, StringComparison.Ordinal)) continue;

                if (normalizedCwd is not null
                 && (cwd is null || !ImportPaths.NormalizeForComparison(cwd).Equals(normalizedCwd, ImportPaths.PathComparison))) continue;

                if (sinceUtc is { } cutoff && firstTs is { } ts && ts < cutoff) continue;

                result.Add(new DiscoveredSession(dashless, Vendor, cwd, firstTs,
                    new Dictionary<string, object?> { [FormatKey] = format, [DirKey] = dir }));
            } catch {
                continue; // a hostile/unreadable session dir must not abort the scan
            }
        }

        return Task.FromResult<IReadOnlyList<DiscoveredSession>>(result);
    }

    IEnumerable<(string Dir, string Format)> EnumerateSessionDirs(CancellationToken ct) {
        var unifiedRoot = Path.Combine(_sessionLogsDir, "unified");
        if (Directory.Exists(unifiedRoot))
            foreach (var dir in Directory.EnumerateDirectories(unifiedRoot)) {
                ct.ThrowIfCancellationRequested();
                yield return (dir, "unified");
            }

        foreach (var dir in Directory.EnumerateDirectories(_sessionLogsDir, "session_*")) {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(Path.Combine(dir, "messages.jsonl"))) yield return (dir, "legacy");
        }
    }

    public async Task<IReadOnlyList<ImportCommand.SessionClassification>> ClassifyAsync(
            IReadOnlyList<DiscoveredSession> sessions, ClassifyContext ctx, CancellationToken ct) {
        var results = new List<ImportCommand.SessionClassification>(sessions.Count);

        foreach (var s in sessions) {
            var meta = new SessionMetadata { SessionId = s.SessionId, Cwd = s.Cwd, FirstTimestamp = s.FirstTimestamp };

            IReadOnlyList<string> lines;
            try { lines = Materialize(s.SourceMeta).Lines; }
            catch { results.Add(RoutedImportClassifier.Classification(s, meta, Vendor, ImportCommand.ClassificationStatus.ProbeError, 0, "transcript read failed")); continue; }

            var nonBlank = lines.Count(l => !string.IsNullOrWhiteSpace(l));
            if (nonBlank == 0) { results.Add(RoutedImportClassifier.Classification(s, meta, Vendor, ImportCommand.ClassificationStatus.ProbeError, 0, "empty transcript")); continue; }
            if (nonBlank < ctx.MinLines) { results.Add(RoutedImportClassifier.Classification(s, meta, Vendor, ImportCommand.ClassificationStatus.TooShort, nonBlank)); continue; }

            if (ctx.ExcludeBeforeProbeAsync is { } exclude
             && await exclude(RoutedImportClassifier.Classification(s, meta, Vendor, ImportCommand.ClassificationStatus.New, nonBlank)) is { } excluded) {
                results.Add(excluded);
                continue;
            }

            int? serverLastLine;
            try { serverLastLine = await Client(ctx.HttpClient, ctx.BaseUrl).FetchServerLastLineAsync(s.SessionId, ct); }
            catch (SessionDeletedException) { results.Add(RoutedImportClassifier.Classification(s, meta, Vendor, ImportCommand.ClassificationStatus.Deleted, nonBlank)); continue; }
            catch { results.Add(RoutedImportClassifier.Classification(s, meta, Vendor, ImportCommand.ClassificationStatus.ProbeError, nonBlank, "watermark probe failed")); continue; }

            var lastLineIndex = LastNonBlankIndex(lines);
            var status        = ImportCommand.ClassificationStatus.New;
            var resumeFromLn  = 0;

            if (serverLastLine is { } srv) {
                // Unified history can remove or replace entries; only legacy files have a stable physical frontier
                var ledger = !ctx.Reimport && s.SourceMeta[FormatKey] is "legacy" ? ctx.TranscriptLedger : null;
                resumeFromLn = ledger?.ResumeFrom(ctx.BaseUrl, s.SessionId, srv) ?? srv + 1;
                status = resumeFromLn > lastLineIndex
                    ? ImportCommand.ClassificationStatus.AlreadyLoaded
                    : ImportCommand.ClassificationStatus.Partial;
            }

            results.Add(new ImportCommand.SessionClassification {
                SessionId = s.SessionId, FilePath = "", EncodedCwd = "", Meta = meta,
                Status = status, Vendor = Vendor, ResumeFromLine = resumeFromLn, TotalLines = nonBlank, SourceMeta = s.SourceMeta,
            });
        }

        return results;
    }

    public async Task<ImportSessionResult> ImportSessionAsync(
            ImportCommand.SessionClassification classification, ImportContext ctx, CancellationToken ct) {
        IReadOnlyList<string>              lines;
        IReadOnlyList<MistralVibeSubagent> subagents;
        try {
            (lines, var named) = Materialize(classification.SourceMeta!);

            // The session's own word first, because only it names a subagent's type. The stores are searched here and not at
            // the classification, which would miss a subagent started since.
            subagents = [.. named.Concat(_childrenBySession.Value[Path.GetFileName(SessionDir(classification))]).DistinctBy(s => s.ChildSessionId, StringComparer.Ordinal)];
        }
        catch { return ImportOutcome.Failed; }
        if (lines.Count == 0) return ImportOutcome.Failed;

        // Lifecycle-before-transcript ordering: a transcript advancing the watermark past a failed
        // lifecycle POST would strand the session lifecycle-less. Re-runs are idempotent server-side.
        var startPayload = BuildSessionStartPayload(classification.SessionId, SessionDir(classification), classification.Meta.Cwd, classification.Meta.FirstTimestamp);
        if (ctx.VisibilityStampFor(classification.Status) is { } visibility) startPayload["default_visibility"] = visibility;
        if (!await Client(ctx.HttpClient, ctx.BaseUrl).PostSyntheticHookAsync("session-start/mistral-vibe", startPayload, ct)) return ImportOutcome.Failed;

        // Best effort: a session the server cannot attribute is still worth importing.
        if (classification.Meta.Cwd is { Length: > 0 } cwd && await detectRepository(cwd) is { } repo)
            await Client(ctx.HttpClient, ctx.BaseUrl).PostRepositoryAsync(classification.SessionId, Vendor, repo, ct);

        var startLine = classification.ResumeFromLine;

        // SendTranscriptBatches reads a file; a legacy session already is one, a unified session is
        // flattened into a temporary file that is deleted once sent.
        var (filePath, isTemp) = ResolveTranscriptFile(classification.SourceMeta!, lines);
        var checkpoint = new TranscriptImportCheckpoint(ctx);
        int  sent;
        bool sentChildContent;
        try {
            sent = await SessionImporter.SendTranscriptBatches(
                httpClient: ctx.HttpClient, baseUrl: ctx.BaseUrl, sessionId: classification.SessionId,
                filePath: filePath, agentId: null, startLine: startLine, time: time, vendor: Vendor,
                progress: checkpoint, completeLines: checkpoint.CompleteLines);

            sentChildContent = await ImportSubagentsAsync(ctx, classification.SessionId, SessionDir(classification), subagents, ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch {
            return ImportOutcome.Failed;
        } finally {
            if (isTemp) DeleteTemporary(filePath);
        }

        if (!await Client(ctx.HttpClient, ctx.BaseUrl).PostSyntheticHookAsync("session-end/mistral-vibe",
                BuildSessionEndPayload(classification.SessionId, SessionDir(classification), classification.Meta.Cwd, FirstEntryTime(lines.Reverse())), ct)) return ImportOutcome.Failed;

        if (classification.SourceMeta![FormatKey] is "legacy")
            await checkpoint.RecordAsync(classification.SessionId, ct);

        var outcome = startLine > 0 ? ImportOutcome.Resumed : sent == 0 ? ImportOutcome.Skipped : ImportOutcome.Loaded;

        var loadedSessionGrew = classification.Status is ImportCommand.ClassificationStatus.AlreadyLoaded && sent > 0;

        return new ImportSessionResult(outcome, sentChildContent || loadedSessionGrew);
    }

    /// <summary>Each spawned subagent whose store is on disk, registered first (fail-closed) and resumed
    /// above what the server already holds for it. True when any of them sent content.</summary>
    async Task<bool> ImportSubagentsAsync(
            ImportContext ctx, string sessionId, string sessionDir, IReadOnlyList<MistralVibeSubagent> subagents, CancellationToken ct) {
        var client  = Client(ctx.HttpClient, ctx.BaseUrl);
        var sentAny = false;

        foreach (var subagent in subagents) {
            ct.ThrowIfCancellationRequested();

            if (subagent.AgentId is not { } agentId) continue;

            var childDir = Path.Combine(Path.GetDirectoryName(sessionDir)!, subagent.ChildSessionId);
            if (!Directory.Exists(childDir)) continue;

            var agentType = subagent.AgentType ?? "subagent";

            // The server forgets across a restart that it recorded a start, and would record a second run of the subagent.
            var watermark = await client.FetchServerWatermarkAsync(sessionId, ct, agentId);
            if (watermark is null
             && !await client.PostSyntheticHookAsync("subagent-start", SubagentHookPayloads.Start(sessionId, agentId, agentType, childDir, strict: true), ct))
                throw new HttpRequestException($"subagent-start failed for {subagent.ChildSessionId}");

            var filePath = WriteTemporary(StampedLines(MistralVibeUnifiedStore.Read(childDir)));
            try {
                sentAny |= await SessionImporter.SendTranscriptBatches(
                    httpClient: ctx.HttpClient, baseUrl: ctx.BaseUrl, sessionId: sessionId,
                    filePath: filePath, agentId: agentId, startLine: watermark is { } w and >= 0 ? w + 1 : 0,
                    time: time, vendor: Vendor, failOnError: true, progress: ctx.Progress) > 0;
            } finally {
                DeleteTemporary(filePath);
            }

            if (!await client.PostSyntheticHookAsync("subagent-stop", SubagentHookPayloads.Stop(sessionId, agentId, agentType, childDir, strict: true), ct))
                throw new HttpRequestException($"subagent-stop failed for {subagent.ChildSessionId}");
        }

        return sentAny;
    }

    // ── format resolution ────────────────────────────────────────────────────────────────────────

    (IReadOnlyList<string> Lines, IReadOnlyList<MistralVibeSubagent> Subagents) Materialize(IReadOnlyDictionary<string, object?> sourceMeta) =>
        Materialize((string)sourceMeta[DirKey]!, (string)sourceMeta[FormatKey]!);

    (IReadOnlyList<string> Lines, IReadOnlyList<MistralVibeSubagent> Subagents) Materialize(string dir, string format) {
        if (format != "unified") return (File.ReadLinesShared(Path.Combine(dir, "messages.jsonl")).ToList(), []);

        var session = MistralVibeUnifiedStore.Read(dir);

        return (StampedLines(session), session.Subagents);
    }

    /// <summary>A unified session's whole token total rides its last assistant message, the same
    /// stamp a live recording spreads across turns.</summary>
    IReadOnlyList<string> StampedLines(MistralVibeSession session) => session.Partial
        ? throw new IOException("part of the session could not be read, and what is left would pass for all of it")
        : MistralVibeUsageStamp.Apply(session.Lines, MistralVibeTokenUsage.Zero, session.Usage,
            MistralVibeConfigToml.ConfiguredModel(paths.ConfigToml));

    static (string Path, bool IsTemp) ResolveTranscriptFile(IReadOnlyDictionary<string, object?> sourceMeta, IReadOnlyList<string> lines) {
        var dir = (string)sourceMeta[DirKey]!;
        return (string)sourceMeta[FormatKey]! == "legacy" ? (Path.Combine(dir, "messages.jsonl"), false) : (WriteTemporary(lines), true);
    }

    static string WriteTemporary(IReadOnlyList<string> lines) {
        var temp = Path.Combine(Path.GetTempPath(), $"kcap-vibe-{Guid.NewGuid():N}.jsonl");
        File.WriteAllLines(temp, lines);
        return temp;
    }

    static void DeleteTemporary(string path) {
        try { File.Delete(path); } catch { /* best effort */ }
    }

    (string? SessionId, string? Cwd, DateTimeOffset? FirstTs) ReadMeta(string dir, string format) {
        var metaPath = Path.Combine(dir, "meta.json");
        string? sessionId = format == "unified" ? Path.GetFileName(dir) : null; // unified dir name IS the session id
        string? cwd = null;
        DateTimeOffset? firstTs = null;

        if (File.Exists(metaPath)) {
            try {
                using var doc = JsonDocument.Parse(File.ReadAllTextShared(metaPath));
                var root = doc.RootElement;
                sessionId ??= root.Str("session_id") ?? root.Str("sessionId") ?? root.Str("id");
                // Vibe nests the cwd under `environment.working_directory`, with `origin_directory` as
                // the top-level fallback; the session's own clock is `start_time`.
                cwd = root.Obj("environment")?.Str("working_directory") ?? root.Str("origin_directory");
                var ts = root.Str("start_time") ?? root.Str("created_at") ?? root.Str("startTime");
                if (ts is not null && DateTimeOffset.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
                    firstTs = parsed;
            } catch { /* fall through to what we have */ }
        }

        // The folder's own time comes last: copying a store makes it later than the entries.
        firstTs ??= TryGetFirstEntryTime(dir, format) ?? TryGetCreationUtc(dir);
        return (sessionId, cwd, firstTs);
    }

    DateTimeOffset? TryGetFirstEntryTime(string dir, string format) {
        try { return FirstEntryTime(Materialize(dir, format).Lines); } catch { return null; }
    }

    static DateTimeOffset? TryGetCreationUtc(string dir) {
        try { return File.GetCreationTimeUtc(dir); } catch { return null; }
    }

    /// <summary>The time of the first line that carries one; null for a legacy transcript, whose lines carry none.</summary>
    static DateTimeOffset? FirstEntryTime(IEnumerable<string> lines) {
        foreach (var line in lines) {
            try {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.IsObject && doc.RootElement.Num("createdAt") is { } ms) return DateTimeOffset.FromUnixTimeMilliseconds(ms);
            } catch (Exception e) when (e is JsonException or ArgumentOutOfRangeException) { }
        }

        return null;
    }

    static int LastNonBlankIndex(IReadOnlyList<string> lines) {
        for (var i = lines.Count - 1; i >= 0; i--)
            if (!string.IsNullOrWhiteSpace(lines[i])) return i;
        return 0;
    }

    // ── synthetic lifecycle POSTs (mirror of the other routed sources) ────────────────────────────

    static string SessionDir(ImportCommand.SessionClassification classification) =>
        (string)classification.SourceMeta![DirKey]!;

    // The generic session-start/end routes bind Claude-shaped records, which require transcript_path
    // and cwd and take an end reason only from their own set.
    static JsonObject BuildSessionStartPayload(string sessionId, string transcriptPath, string? cwd, DateTimeOffset? startedAt) {
        var payload = new JsonObject {
            ["hook_event_name"] = "SessionStart",
            ["session_id"]      = sessionId,
            ["transcript_path"] = transcriptPath,
            ["cwd"]             = cwd ?? "",
            ["source"]          = "startup",
        };
        if (cwd is not null && GitRepository.FindRoot(cwd) is { } workspaceRoot) payload["workspace_root"] = workspaceRoot;
        if (startedAt is { } ts) payload["started_at"] = ts.ToString("O");
        payload["origin"] = ImportOrigins.Historical;
        return payload;
    }

    static JsonObject BuildSessionEndPayload(string sessionId, string transcriptPath, string? cwd, DateTimeOffset? endedAt) {
        var payload = new JsonObject {
            ["hook_event_name"] = "SessionEnd",
            ["session_id"]      = sessionId,
            ["transcript_path"] = transcriptPath,
            ["cwd"]             = cwd ?? "",
            ["reason"]          = "Other",
        };
        if (endedAt is { } ts) payload["ended_at"] = ts.ToString("O");
        payload["origin"] = ImportOrigins.Historical;
        return payload;
    }

    RoutedImportClient Client(HttpClient http, string baseUrl) => new(http, time, baseUrl);
}
