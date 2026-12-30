using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Cursor;
using Capacitor.Cli.Harness.Titles;
using Capacitor.Cli.Recording.Harness.Titles;
using Capacitor.Cli.Recording.PrDetection;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Sqlite.Harness.Cursor;

namespace Capacitor.Cli.Harness.Cursor;

/// <summary>
/// Discover + classify + import historical Cursor agent sessions from
/// <c>~/.cursor/projects/&lt;sanitized&gt;/agent-transcripts/&lt;sid&gt;/&lt;sid&gt;.jsonl</c>, or from
/// the same layout under the directory Grok Build's desktop app keeps.
/// Each JSONL file is one session in Anthropic content-block format — the same
/// shape the live hook path ships per line via
/// <see cref="CursorTranscriptBackfill"/>, so historical and live import
/// converge on a single canonical-event stream on the server.
///
/// <para>
/// The <c>&lt;sanitized&gt;</c> path segment is Cursor's encoding of the
/// workspace folder (leading slash stripped, remaining separators rewritten
/// as <c>-</c>). The encoding is lossy — folder names that contain <c>-</c>
/// produce ambiguous reversals — so we don't try to invert it. Instead we
/// derive a sanitized-name → real-folder lookup by walking
/// <c>workspaceStorage/&lt;hash&gt;/workspace.json</c> and applying the same
/// forward encoding. Sessions whose <c>&lt;sanitized&gt;</c> doesn't match any
/// known workspace are still imported, just without <c>cwd</c> / git owner+repo
/// — the orchestrator's repo / path exclusion machinery is the only feature
/// that loses fidelity there.
/// </para>
/// </summary>
internal sealed class CursorImportSource : IImportSource {
    readonly string                                      _projectsDir;
    readonly string                                      _workspaceStorageDir;
    readonly Lazy<IReadOnlyDictionary<string, string?>>  _sanitizedToFolder;
    readonly Func<string, Task<RepositoryPayload?>>      _repoDetector;

    // per-cwd cache of the detected repo payload, populated during
    // ImportSessionAsync. Historical import can walk many sessions that share one workspace
    // folder — without this, each session would re-run repo detection for the same cwd. Keyed
    // by the resolved workspace folder (Ordinal — the same string ImportSessionAsync already
    // compares against SourceMeta["WorkspaceFolder"], no case-folding needed for a cache key).
    // Caches the RepositoryPayload rather than the built JsonObject: a JsonNode can only ever
    // have one parent, so reusing the same JsonObject instance across two sessions' payloads
    // throws InvalidOperationException on the second attach — BuildRepositoryNode must be
    // called fresh per session from the cached payload.
    readonly Dictionary<string, RepositoryPayload?> _repoCache = new(StringComparer.Ordinal);
    readonly ConfigRoot                             _config;
    readonly CursorMarkers                          _markers;

    readonly TimeProvider _time;
    readonly CursorPaths? _titlePaths;
    readonly CursorPaths? _desktop;

    /// <param name="titlePaths">Where the session's own title is read from; null reads none.</param>
    /// <param name="desktop">Set when <paramref name="projectsDir"/> is the desktop app's, whose own record of a session
    /// gives its workspace and start.</param>
    public CursorImportSource(
        ConfigRoot                               config,
        string                                   projectsDir,
        string                                   workspaceStorageDir,
        GitProviderRouter                        router,
        TimeProvider                             time,
        Func<string, Task<RepositoryPayload?>>?  repoDetector                = null,
        CursorPaths?                             titlePaths                  = null,
        CursorPaths?                             desktop                     = null
    ) {
        _time                = time;
        _titlePaths          = titlePaths;
        _desktop             = desktop;
        _config              = config;
        _markers             = new CursorMarkers(config, time);
        _projectsDir         = projectsDir;
        _workspaceStorageDir = workspaceStorageDir;
        _sanitizedToFolder   = new Lazy<IReadOnlyDictionary<string, string?>>(BuildSanitizedToFolderMap);
        // historical import must never attach a live PR to an old session —
        // stamping today's open PR onto a transcript from weeks ago is an anachronism, and it's
        // exactly the wasted `gh pr view` / `glab api` round-trip per cwd that already
        // skips for the other import sources. detectPullRequest:false still resolves
        // owner/repo/branch (BuildRepositoryNode's non-PR fields), so imported sessions keep
        // grouping under their repo — they just never carry pr_number/pr_title/pr_url/pr_head_ref.
        // The LIVE Cursor hook path (CursorHookCommand → EnrichWithRepositoryInfoFromCwd) is a
        // separate call site untouched by this default and keeps live PR detection.
        _repoDetector        = repoDetector ?? (cwd => RepositoryDetection.DetectRepositoryAsync(router, config, cwd, time, detectPullRequest: false));
    }

    /// <summary>
    /// On Windows and macOS the filesystem is case-insensitive; on Linux it
    /// isn't. The workspace.json scan and Cursor's sanitized path segment both
    /// preserve case, but two equally-valid folder paths can differ only in
    /// case on the case-insensitive platforms, so we compare cwd accordingly.
    /// </summary>
    // Normalize separators to '/' and drop any trailing slash WITHOUT calling
    // Path.GetFullPath: on Windows GetFullPath rebases a driveless rooted path
    // (e.g. "/Users/me/dev/foo") onto the current drive ("C:\Users\me\dev\foo"),
    // which neither Cursor's sanitized project-dir naming nor a caller-supplied
    // cwd ever carries — breaking the sanitized-key match. Must stay
    // byte-identical to BuildSanitizedToFolderMap's normalization.
    static string NormalizeForComparison(string path) {
        var p = path.Replace('\\', '/').TrimEnd('/');

        return p.Length == 0 ? "/" : p;
    }

    public HarnessId Vendor => HarnessId.Cursor;

    public bool IsAvailable => Directory.Exists(_projectsDir);

    /// <summary>
    /// False — Cursor sessions ship a transcript-derived title via the live
    /// hook path. The historical importer feeds the same transcript route, so
    /// the server's title pipeline handles naming without help from the CLI.
    /// </summary>
    public bool SupportsTitleGeneration => false;
    public bool AttachesChildContentOnReplay => true; // subagent lifecycle+content on replay

    /// <summary>
    /// Strip dashes from a Cursor session id. The server stores Cursor sessions
    /// under <c>AgentSession-{dashless}</c> streams, so the <c>--session</c>
    /// filter must compare dashless on both sides.
    /// </summary>
    public static string NormalizeCursorSessionId(string id) => id.Replace("-", "");

    /// <summary>
    /// Apply Cursor's workspace-path encoding: strip the leading separator and
    /// replace remaining ones with <c>-</c>. The reverse direction is ambiguous
    /// (folder names can contain <c>-</c>) so we go forward only.
    /// </summary>
    internal static string EncodeWorkspacePath(string folder) {
        var trimmed = folder.TrimStart('/', '\\');
        return trimmed.Replace('/', '-').Replace('\\', '-');
    }

    public Task<IReadOnlyList<DiscoveredSession>> DiscoverAsync(DiscoveryFilters filters, CancellationToken ct) {
        if (!Directory.Exists(_projectsDir))
            return Task.FromResult<IReadOnlyList<DiscoveredSession>>([]);

        var sessionFilter = filters.FilterSession is { } sf ? NormalizeCursorSessionId(sf) : null;
        var normalizedCwd = filters.FilterCwd is { } cwd ? NormalizeForComparison(cwd) : null;
        var sinceUtc      = filters.Since is { } since
            ? new DateTimeOffset(since.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), TimeSpan.Zero)
            : (DateTimeOffset?)null;

        var sanitizedMap = _sanitizedToFolder.Value;
        var result       = new List<DiscoveredSession>();

        foreach (var sanitizedDir in Directory.EnumerateDirectories(_projectsDir)) {
            try {
                var sanitized      = Path.GetFileName(sanitizedDir);
                var transcriptsDir = Path.Combine(sanitizedDir, "agent-transcripts");

                if (!Directory.Exists(transcriptsDir)) continue;

                // sanitizedMap value is null when the sanitized key collided with
                // multiple distinct workspace folders (lossy encoding) — treat as
                // unknown rather than misattributing to one of them.
                sanitizedMap.TryGetValue(sanitized, out var workspaceFolder);

                foreach (var sessionDir in Directory.EnumerateDirectories(transcriptsDir)) {
                    try {
                        var sessionDirName = Path.GetFileName(sessionDir);
                        var jsonl          = Path.Combine(sessionDir, sessionDirName + ".jsonl");

                        if (!File.Exists(jsonl)) continue;

                        var dashless = NormalizeCursorSessionId(sessionDirName);

                        if (sessionFilter is not null && !string.Equals(dashless, sessionFilter, StringComparison.Ordinal))
                            continue;

                        if (_desktop is not null && HasFullerCursorCopy(jsonl)) continue;

                        var recorded = _desktop is null ? null : CursorDesktopSession.Read(_desktop, sessionDirName);
                        var folder   = recorded?.Workspace is { } named ? NormalizeForComparison(named) : workspaceFolder;

                        if (normalizedCwd is not null
                         && (folder is null || !folder.Equals(normalizedCwd, ImportPaths.PathComparison))) {
                            continue;
                        }

                        // Use the JSONL file's creation time as the session-start
                        // proxy. Cursor's transcript JSONL lines carry no timestamp
                        // field (Anthropic content-block format without metadata),
                        // and the file is created when the session starts and
                        // appended throughout — so birth-time on supported
                        // filesystems (APFS, NTFS) is the closest proxy.
                        //
                        // `--since` MUST gate on session-start, not last-modified,
                        // or any old session appended to after the cutoff would be
                        // re-imported.
                        //
                        // Linux note: .NET's File.GetCreationTimeUtc on Linux ext4
                        // falls back to mtime when btime isn't queryable. On those
                        // hosts started_at == ended_at and `--since` effectively
                        // gates on last-write. Acceptable degradation — most Cursor
                        // users are on macOS/Windows and the production behavior is
                        // still strictly better than not having `--since` at all.
                        DateTimeOffset? firstTimestamp = null;
                        try {
                            firstTimestamp = recorded?.StartedAt ?? File.GetCreationTimeUtc(jsonl);
                        } catch {
                            // Best effort.
                        }

                        if (sinceUtc is { } cutoff && firstTimestamp is { } ts && ts < cutoff) {
                            continue;
                        }

                        result.Add(new DiscoveredSession(
                            SessionId:      dashless,
                            Vendor:         Vendor,
                            Cwd:            folder,
                            FirstTimestamp: firstTimestamp,
                            SourceMeta:     new Dictionary<string, object?> {
                                ["TranscriptPath"]  = jsonl,
                                ["WorkspaceFolder"] = folder,
                                ["SanitizedDir"]    = sanitized,
                            }));
                    } catch {
                        // A hostile/inaccessible session subtree must not abort the whole scan.
                    }
                }
            } catch {
                // A hostile/inaccessible workspace subtree must not abort the whole scan.
                continue;
            }

            ct.ThrowIfCancellationRequested();
        }

        return Task.FromResult<IReadOnlyList<DiscoveredSession>>(result);
    }

    // The app copies Cursor's older sessions into its own directory, and either copy can be carried on from. Import keeps the
    // first source's copy, so the desktop source leaves a session out unless its copy is the longer one.
    bool HasFullerCursorCopy(string desktopTranscript) {
        var cursor = new FileInfo(Path.Combine(_desktop!.ProjectsDir, Path.GetRelativePath(_projectsDir, desktopTranscript)));

        return cursor.Exists && cursor.Length >= new FileInfo(desktopTranscript).Length;
    }

    public async Task<IReadOnlyList<ImportCommand.SessionClassification>> ClassifyAsync(
            IReadOnlyList<DiscoveredSession> sessions,
            ClassifyContext                   ctx,
            CancellationToken                 ct
        ) {
        var results = new List<ImportCommand.SessionClassification>(sessions.Count);

        // Per-workspace repo cache so we only run RepositoryDetection once per
        // unique cwd in this Classify call — sessions cluster heavily inside
        // the same workspace folder.

        // correlate subagent (child) sessions to their parent by prompt-hash across
        // all discovered transcripts. A child is ingested under the parent's AgentSubsession
        // stream *by the parent's own import* (subagent-start → transcript-with-agent_id →
        // subagent-stop, before the parent's session-end) rather than as a separate top-level
        // session. Doing it inside the parent import guarantees the parent's SessionEnded stays
        // the last event on its stream — a subagent-start posted after a parallel parent's
        // session-end would reactivate the ended parent (SubagentStarted is a reactivation event).
        //
        // the correlator's INPUT is widened to every session under the SAME
        // workspace's agent-transcripts/ dir — ignoring --session/--cwd/--since/scope for this
        // internal step (cheap local file reads only). Without this, a `--session <child>`
        // (or --cwd/--since-narrowed) import only ever sees the child in `sessions`, so it can
        // never discover the parent's Task prompt and the child would wrongly import top-level.
        // Repo detection below still runs ONLY on the filtered `sessions` slice — this widening
        // is purely a same-workspace file scan, no git/network work.
        // Same-workspace discovery below is only meant to ensure a filtered/scoped
        // import can still SEE a parent for visibility purposes — it must also CONSTRAIN
        // correlation. Correlating across the union of every workspace touched by this classify
        // call would let a child in workspace A link to a parent in workspace B whenever their
        // canonical prompt hashes happened to match, corrupting nesting/attribution. Each
        // workspace gets its own path map and its own Correlate() call; the resulting links are
        // merged (session ids are unique across workspaces, so no collisions).
        var pathBySession      = new Dictionary<string, string>(StringComparer.Ordinal); // flat, for child-path lookups only
        // Keyed on the parts, not a joined string: (dir, null) for a real workspace and (null, id)
        // for a synthetic bucket cannot collide, whatever a directory happens to be called.
        var pathsByWorkspace   = new Dictionary<(string? SanitizedDir, string? SessionId), Dictionary<string, string>>();

        Dictionary<string, string> WorkspaceMap((string? SanitizedDir, string? SessionId) key) {
            if (!pathsByWorkspace.TryGetValue(key, out var map))
                pathsByWorkspace[key] = map = new Dictionary<string, string>(StringComparer.Ordinal);
            return map;
        }

        var sanitizedDirs = sessions
            .Select(s => s.SourceMeta.TryGetValue("SanitizedDir", out var sd) ? sd as string : null)
            .Where(sd => sd is not null)
            .Select(sd => sd!)
            .Distinct(StringComparer.Ordinal);

        foreach (var sanitizedDir in sanitizedDirs) {
            var workspaceMap = WorkspaceMap((sanitizedDir, null));
            foreach (var (sid, path) in DiscoverSameWorkspaceSessionPaths(sanitizedDir, ct)) {
                workspaceMap[sid] = path;
                pathBySession[sid] = path;
            }
        }

        // Ensure every session actually being classified in this run is present even if its own
        // workspace directory couldn't be (re-)walked above (e.g. injected SourceMeta without a
        // SanitizedDir in a test double) — this run's own slice must never be lost. Keyed by the
        // session's own SanitizedDir so correlation stays workspace-scoped; a session with no
        // SanitizedDir gets an isolated per-session bucket since its true peer set is unknown.
        foreach (var s in sessions) {
            if (!s.SourceMeta.TryGetValue("TranscriptPath", out var tp) || tp is not string p || p.Length == 0)
                continue;

            (string? SanitizedDir, string? SessionId) workspaceKey =
                s.SourceMeta.TryGetValue("SanitizedDir", out var sd) && sd is string sdStr
                    ? (sdStr, null)
                    : (null, s.SessionId);

            WorkspaceMap(workspaceKey)[s.SessionId] = p;
            pathBySession[s.SessionId] = p;
        }

        var subagentLinks = new Dictionary<string, CursorSubagentCorrelator.SubagentLink>(StringComparer.Ordinal);
        foreach (var workspaceMap in pathsByWorkspace.Values)
            foreach (var (childId, lnk) in CursorSubagentCorrelator.Correlate(workspaceMap.Select(kv => (kv.Key, kv.Value))))
                subagentLinks[childId] = lnk;

        // A child under its parent's subagents/ directory is linked by that directory alone. It stays out of the
        // correlator: its own Task prompts would otherwise make it a candidate parent, which can claim its parent or
        // make another session's match ambiguous.
        var directoryChildren = new HashSet<string>(StringComparer.Ordinal);
        foreach (var workspaceMap in pathsByWorkspace.Values) {
            foreach (var (parentId, parentPath) in workspaceMap) {
                foreach (var (childId, childPath) in CursorSubagentTranscripts.Under(Path.GetDirectoryName(parentPath)!)) {
                    pathBySession[childId] = childPath;
                    if (!subagentLinks.TryGetValue(childId, out var matched) || matched.ParentSessionId != parentId)
                        subagentLinks[childId] = new CursorSubagentCorrelator.SubagentLink(parentId, null);
                    directoryChildren.Add(childId);
                }
            }
        }

        // A parent's import sends its children but not theirs, so a directory child of a prompt-matched child goes
        // under the session at the top of that chain.
        foreach (var childId in directoryChildren) {
            var link = subagentLinks[childId];
            var root = link.ParentSessionId;
            var seen = new HashSet<string>(StringComparer.Ordinal) { childId };
            while (subagentLinks.TryGetValue(root, out var up) && seen.Add(root)) root = up.ParentSessionId;
            if (root != link.ParentSessionId) subagentLinks[childId] = new CursorSubagentCorrelator.SubagentLink(root, link.SubagentType);
        }
        var childrenByParent = new Dictionary<string, List<CursorSubagentChild>>(StringComparer.Ordinal);
        var childLedger      = ctx.Reimport ? null : ctx.TranscriptLedger;
        foreach (var (childId, lnk) in subagentLinks) {
            if (!childrenByParent.TryGetValue(lnk.ParentSessionId, out var kids)) {
                kids = [];
                childrenByParent[lnk.ParentSessionId] = kids;
            }
            var childPath = pathBySession.GetValueOrDefault(childId, "");
            var mark      = childLedger is null || childPath.Length == 0
                ? null
                : await childLedger.SubagentFileMarkAsync(ctx.BaseUrl, lnk.ParentSessionId, childId, childPath, ct);
            kids.Add(new CursorSubagentChild(childId, childPath, lnk.SubagentType, directoryChildren.Contains(childId), mark));
        }

        foreach (var s in sessions) {
            var transcriptPath = (string)s.SourceMeta["TranscriptPath"]!;

            var meta = new SessionMetadata {
                SessionId      = s.SessionId,
                Cwd            = s.Cwd,
                FirstTimestamp = s.FirstTimestamp,
            };

            // A session already quarantined by the live watcher's runtime rewrite guard must never
            // be fed back through `kcap import` either: that's exactly the corrupted line-number
            // source the quarantine exists to shut off. Quarantine is always keyed on the FAMILY
            // identity — the top-level (parent) session id — since CursorRewriteGuard is
            // constructed from the watcher process's own `sessionId` argument, which for a
            // spawned CHILD watcher is the parent id (ProcessWatcherSpawner.BuildSpawnArgs:
            // sessionIdOverride ?? key). ResolveQuarantineIdentity resolves that mapping — see its
            // doc for the fallback when the parent transcript is inaccessible or missing, so the
            // parent is absent from `subagentLinks`.
            var quarantineIdentity = ResolveQuarantineIdentity(_config, s.SessionId, subagentLinks);

            if (_markers.IsQuarantined(quarantineIdentity)) {
                results.Add(RoutedImportClassifier.Classification(s, meta, Vendor, ImportCommand.ClassificationStatus.ProbeError, totalLines: 0,
                                               probeErrorReason: "cursor session quarantined (transcript rewrite detected) — not imported"));
                continue;
            }

            int? lastNonBlankIndex;
            int  nonBlankCount;
            try {
                (lastNonBlankIndex, nonBlankCount) = await ReadTranscriptStatsAsync(transcriptPath, ct);
            } catch {
                results.Add(RoutedImportClassifier.Classification(s, meta, Vendor, ImportCommand.ClassificationStatus.ProbeError, totalLines: 0,
                                               probeErrorReason: "transcript read failed"));
                continue;
            }

            if (lastNonBlankIndex is null) {
                results.Add(RoutedImportClassifier.Classification(s, meta, Vendor, ImportCommand.ClassificationStatus.ProbeError, totalLines: 0,
                                               probeErrorReason: "empty transcript"));
                continue;
            }

            if (nonBlankCount < ctx.MinLines) {
                results.Add(RoutedImportClassifier.Classification(s, meta, Vendor, ImportCommand.ClassificationStatus.TooShort, totalLines: nonBlankCount));
                continue;
            }

            if (ctx.ExcludeBeforeProbeAsync is { } exclude
             && await exclude(RoutedImportClassifier.Classification(s, meta, Vendor, ImportCommand.ClassificationStatus.New, nonBlankCount)) is { } excluded) {
                results.Add(excluded);
                continue;
            }

            int? serverLastLine;
            try {
                serverLastLine = await Client(ctx.HttpClient, ctx.BaseUrl).FetchServerWatermarkAsync(s.SessionId, ct);
            } catch (SessionDeletedException) {
                results.Add(RoutedImportClassifier.Classification(s, meta, Vendor, ImportCommand.ClassificationStatus.Deleted, totalLines: nonBlankCount));
                continue;
            } catch {
                results.Add(RoutedImportClassifier.Classification(s, meta, Vendor, ImportCommand.ClassificationStatus.ProbeError, totalLines: nonBlankCount,
                                               probeErrorReason: "watermark probe failed"));
                continue;
            }

            // Ended-at contract: unlike Copilot (session.shutdown record) or
            // Gemini/Pi (per-record "timestamp" field), Cursor's Anthropic content-block
            // transcript carries no authoritative session-end record to tail-scan. The
            // fallback is: the last parsed user-wrapper timestamp when the normalizer
            // surfaced one (live-hook path), else this file's last-write time. Do NOT
            // treat a tail-scan of this transcript as authoritative — there is no
            // per-line timestamp field here the way there is for Gemini/Pi.
            try {
                meta.LastTimestamp = File.GetLastWriteTimeUtc(transcriptPath);
            } catch {
                // Best effort.
            }



            var status       = ImportCommand.ClassificationStatus.New;
            var resumeFromLn = 0;
            TranscriptImportMark? resumeMark = null;

            if (serverLastLine is { } srv) {
                var ledger = ctx.Reimport ? null : ctx.TranscriptLedger;
                if (ledger is not null) resumeMark = await ledger.MatchFileAsync(ctx.BaseUrl, s.SessionId, srv, transcriptPath, ct);
                resumeFromLn = resumeMark?.Lines ?? srv + 1;
                status = resumeFromLn > lastNonBlankIndex.Value
                    ? ImportCommand.ClassificationStatus.AlreadyLoaded
                    : ImportCommand.ClassificationStatus.Partial;
            }

            // A capped run only picks a parent with something left to send, so a child in its subagents/ directory with
            // lines past its mark makes the parent resumable; the parent's own lines still start past its end. A
            // prompt-matched child is left out: this run may exclude it, and then the parent would hold a slot it
            // sends nothing for.
            if (status is ImportCommand.ClassificationStatus.AlreadyLoaded
             && childLedger is not null
             && childrenByParent.TryGetValue(s.SessionId, out var ownChildren)
             && await AnyChildPastItsMarkAsync(ownChildren, ct))
                status = ImportCommand.ClassificationStatus.Partial;

            // A prompt-matched child is delivered under its parent, so once a mark says that delivery covers the file,
            // its own stream (or its absence) says nothing about what is left. Reconciliation puts the standalone
            // status back if the parent is not imported in this run.
            var sourceMeta = StampSubagentMeta(s.SourceMeta, s.SessionId, quarantineIdentity, subagentLinks, childrenByParent, resumeMark);
            if (status is not ImportCommand.ClassificationStatus.AlreadyLoaded
             && subagentLinks.TryGetValue(s.SessionId, out var asChild)
             && childrenByParent.TryGetValue(asChild.ParentSessionId, out var siblings)
             && siblings.Find(k => k.SessionId == s.SessionId)?.Mark is { } nested
             && nested.Lines > lastNonBlankIndex.Value) {
                var d = new Dictionary<string, object?>(sourceMeta) {
                    [StandaloneStatusKey]         = status,
                    [StandaloneResumeFromLineKey] = resumeFromLn,
                };
                sourceMeta = d;
                status     = ImportCommand.ClassificationStatus.AlreadyLoaded;
            }

            results.Add(new ImportCommand.SessionClassification {
                SessionId       = s.SessionId,
                // FilePath stays empty: ImportCommand routes sessions with an
                // empty FilePath through the routed phase (ImportSessionAsync),
                // and sessions with a populated FilePath through the chain
                // worker — which assumes Claude/Codex-shaped lifecycle hooks
                // (/hooks/session-start without a vendor suffix, defaulting to
                // vendor=claude on the server). Cursor needs the routed phase
                // so the transcript posts via /hooks/transcript with
                // vendor:"cursor". The transcript path lives in SourceMeta.
                FilePath        = "",
                EncodedCwd      = "",
                Meta            = meta,
                Status          = status,
                Vendor          = Vendor,
                ResumeFromLine  = resumeFromLn,
                TotalLines      = nonBlankCount,
                SourceMeta      = sourceMeta,
            });
        }

        return results;
    }

    public async Task<ImportSessionResult> ImportSessionAsync(
            ImportCommand.SessionClassification classification,
            ImportContext                       ctx,
            CancellationToken                   ct
        ) {
        // a correlated subagent child is imported by its parent (below), under the
        // parent's AgentSubsession stream — never as a standalone top-level session.
        //
        // this flag is no longer unconditional. ImportCommand reconciles `routed`
        // right after building it — an ORPHANED child (its correlated parent isn't itself part
        // of this run's plan) has IsSubagentChild/ParentSessionId cleared before reaching here,
        // so this check only still fires for a child whose parent IS about to run its own
        // ImportSessionAsync (and will import this child inline, below in that parent's call).
        // An orphan instead falls through to the ordinary standalone start→transcript→end path.
        if (classification.SourceMeta!.TryGetValue("IsSubagentChild", out var scObj) && scObj is true) {
            return ImportOutcome.Skipped;
        }

        // re-check quarantine FRESH, before ANY lifecycle/transcript
        // delivery. ClassifyAsync's own check (at classification time, above in this file) can be
        // stale by the time this runs: repo probing, an interactive confirmation prompt, or simply
        // queueing behind other sessions in the same import run all give the live watcher's
        // runtime rewrite guard time to trip and write the quarantine marker AFTER this session
        // was already classified clean. QuarantineIdentity (the family/parent id) was resolved
        // once at classify time via ResolveQuarantineIdentity and is stable for the run — only the
        // quarantine STATE needs a fresh disk read here.
        var quarantineIdentity = classification.SourceMeta!.TryGetValue("QuarantineIdentity", out var qiObj) && qiObj is string qi
            ? qi
            : classification.SessionId;

        if (_markers.IsQuarantined(quarantineIdentity)) {
            return ImportOutcome.Skipped;
        }

        var transcriptPath = (string)classification.SourceMeta!["TranscriptPath"]!;

        if (!File.Exists(transcriptPath)) return ImportOutcome.Failed;

        var workspaceFolder = classification.SourceMeta!.TryGetValue("WorkspaceFolder", out var wfObj)
            ? wfObj as string
            : null;

        var (fileCreatedUtc, modifiedUtc) = TryGetTranscriptTimes(transcriptPath);
        var createdUtc = classification.Meta.FirstTimestamp ?? fileCreatedUtc;

        // detect the repo from the workspace folder so the synthetic
        // sessionStart carries a `repository` node → server emits RepositoryDetected
        // and the (historical/backfilled) session groups under its repo. Fail-open:
        // a non-git workspace or detection error leaves it null and unattributed.
        //
        // cached per cwd — a historical import walks every session under a
        // workspace, and many share one cwd, so this only runs detection once per distinct
        // folder for the whole import rather than once per session.
        JsonObject? repositoryNode = null;
        if (workspaceFolder is not null) {
            if (!_repoCache.TryGetValue(workspaceFolder, out var repo)) {
                try {
                    repo = await _repoDetector(workspaceFolder);
                } catch {
                    repo = null;
                }
                _repoCache[workspaceFolder] = repo;
            }
            if (repo is not null) repositoryNode = RepositoryDetection.BuildRepositoryNode(repo);
        }

        // sessionStart MUST succeed before transcript advances the server
        // watermark — otherwise a transient lifecycle failure plus a successful
        // transcript would leave the session permanently lifecycle-less
        // (next run sees AlreadyLoaded and never re-emits). Treat lifecycle
        // POST failure as a hard import failure; the orchestrator surfaces
        // Errored and the user re-runs, which is idempotent on the server
        // (canonical event ids are deterministic).
        var startPayload = BuildSessionStartPayload(classification.SessionId, workspaceFolder, transcriptPath, createdUtc, repositoryNode);
        // The only Cursor path that stamps one: its live hook sets no default_visibility at all.
        if (ctx.VisibilityStampFor(classification.Status) is { } visibility) {
            startPayload["default_visibility"] = visibility;
        }

        var startOk = await Client(ctx.HttpClient, ctx.BaseUrl).PostSyntheticHookAsync(
            "session-start/cursor",
            startPayload,
            ct);
        if (!startOk) return ImportOutcome.Failed;

        // AlreadyLoaded still replays lifecycle and children; its own frontier is a physical line count
        var startLine = classification.Status switch {
            ImportCommand.ClassificationStatus.Partial       => classification.ResumeFromLine,
            ImportCommand.ClassificationStatus.AlreadyLoaded => Math.Max(classification.ResumeFromLine, classification.TotalLines),
            _                                                => 0,
        };

        // re-check again at the transcript boundary: the sessionStart POST
        // that just landed gave the runtime guard another window to trip. Unlike the pre-flight
        // check above (nothing posted yet, so Skipped there is exactly right), the session now
        // legitimately exists server-side — best-effort close it with session-end so it doesn't
        // hang open "active" forever, but send NO transcript content (skip the children too — the
        // same corrupted-source concern applies to them) and surface Failed so a re-run is
        // attempted, which will hit the pre-flight check above and cleanly Skip from then on.
        if (_markers.IsQuarantined(quarantineIdentity)) {
            var abortDurationMs = createdUtc is { } ac && modifiedUtc is { } am && am >= ac
                ? (long?)(am - ac).TotalMilliseconds
                : null;
            await Client(ctx.HttpClient, ctx.BaseUrl).PostSyntheticHookAsync(
                "session-end/cursor",
                BuildSessionEndPayload(classification.SessionId, transcriptPath, abortDurationMs, modifiedUtc),
                ct);
            return ImportOutcome.Failed;
        }

        // the best-effort close-and-fail contract shared by
        // EVERY quarantine-abort seam below (the parent's own mid-transcript trip AND a child's):
        // best-effort session-end so the session doesn't hang open "active" forever (subagent-start
        // may already have posted for a child — this closes the parent/subsession the SAME way
        // regardless of which delivery aborted), and Failed so a re-run hits the pre-flight check
        // above and cleanly Skips from then on. Factored out so the child loop's catch (below) can
        // share it instead of duplicating the parent-batch catch's logic.
        async Task<ImportOutcome> CloseAndFailAsync() {
            var abortDurationMs = createdUtc is { } midAc && modifiedUtc is { } midAm && midAm >= midAc
                ? (long?)(midAm - midAc).TotalMilliseconds
                : null;
            await Client(ctx.HttpClient, ctx.BaseUrl).PostSyntheticHookAsync(
                "session-end/cursor",
                BuildSessionEndPayload(classification.SessionId, transcriptPath, abortDurationMs, modifiedUtc),
                ct);
            return ImportOutcome.Failed;
        }

        var checkpoint = new TranscriptImportCheckpoint(ctx);
        using var fingerprint = new TranscriptImportFingerprint(
            classification.SourceMeta.TryGetValue("ImportPrefixLines", out var prefixLines) && prefixLines is int count ? count : 0,
            classification.SourceMeta.GetValueOrDefault("ImportPrefixSha256") as string);
        int sent;
        try {
            // abortDelivery re-checks the ALREADY-resolved
            // quarantineIdentity (a cheap marker-file read, no correlator re-run) before every
            // 100-line batch. Without this, a quarantine written by the live watcher's runtime
            // rewrite guard between batch 1 and batch 2 (or later) still let every remaining batch
            // post — this closes that window by aborting delivery mid-flight.
            sent = await SessionImporter.SendTranscriptBatches(
                httpClient:    ctx.HttpClient,
                baseUrl:       ctx.BaseUrl,
                sessionId:     classification.SessionId,
                filePath:      transcriptPath,
                agentId:       null,
                startLine:     startLine, time: _time,
                vendor:        Vendor,
                progress:      checkpoint,
                abortDelivery: () => _markers.IsQuarantined(quarantineIdentity),
                completeLines: checkpoint.CompleteLines,
                fingerprint:   fingerprint);
        } catch (SessionImporter.TranscriptDeliveryAbortedException) {
            // Quarantine tripped, or the server blocked a batch at a gap: no remaining batches or
            // children, so a re-run resumes from the server's watermark.
            return await CloseAndFailAsync();
        } catch {
            return ImportOutcome.Failed;
        }

        // import this parent's subagent children BEFORE its session-end, so the
        // parent's SessionEnded remains the last event on its stream. A subagent-start
        // (reactivation event) appended after the parent's SessionEnded would flip the
        // ended parent back to Active. Hard-fail on child failure (same contract as the
        // parent lifecycle) so a re-run — idempotent via deterministic ids — repairs it.
        //
        // track whether any child ACTUALLY sent new transcript bytes,
        // independent of the parent's own `sent`/`startLine`. An AlreadyLoaded parent (nothing
        // past its own watermark) can still attach a previously-unloaded child here — that's
        // real new work, and ImportCommand's IsLifecycleOnlyRoutedReplay must not suppress it.
        //
        // a child-transcript quarantine trip is surfaced as
        // the SAME typed TranscriptDeliveryAbortedException the parent's own delivery throws (see
        // SendSubagentLifecycleAsync below); catching it here routes it through CloseAndFailAsync
        // instead of letting SendSubagentLifecycleAsync's old catch-all swallow it into a bare
        // `false` — which returned Failed WITHOUT ever posting the parent's best-effort session-end,
        // even though this child's subagent-start had already landed (leaving the parent/subsession
        // stuck Active forever, since the quarantine marker makes the NEXT run Skip at preflight
        // rather than repair it).
        var sentChildContent = false;
        if (classification.SourceMeta!.TryGetValue("SubagentChildren", out var kidsObj)
         && kidsObj is List<CursorSubagentChild> children) {
            try {
                foreach (var child in children) {
                    var (childOk, childSent) = await SendSubagentLifecycleAsync(classification.SessionId, child, ctx, quarantineIdentity, ct);
                    if (!childOk) return ImportOutcome.Failed;
                    sentChildContent |= childSent;
                }
            } catch (SessionImporter.TranscriptDeliveryAbortedException) {
                return await CloseAndFailAsync();
            }
        }

        // Best-effort: a cancellation skips it so session-end below still runs.
        if (_titlePaths is not null) {
            try {
                await ImportHarnessTitle.PostFromStoreAsync(
                    HarnessTitleStores.Cursor(_titlePaths, transcriptPath, CursorComposerTitle.ForTranscript(_titlePaths, transcriptPath)),
                    ctx.HttpClient, _time, ctx.BaseUrl, classification.SessionId, ctx.Progress, ct);
            } catch (OperationCanceledException) { }
        }

        // sessionEnd: same hard-fail contract — if it can't be appended, the
        // session would otherwise look perpetually "active" in the read-model.
        var durationMs = createdUtc is { } c && modifiedUtc is { } m && m >= c
            ? (long?)(m - c).TotalMilliseconds
            : null;
        var endOk = await Client(ctx.HttpClient, ctx.BaseUrl).PostSyntheticHookAsync(
            "session-end/cursor",
            BuildSessionEndPayload(classification.SessionId, transcriptPath, durationMs, modifiedUtc),
            ct);
        if (!endOk) return ImportOutcome.Failed;

        await checkpoint.RecordAsync(classification.SessionId, ct, fingerprint.Sha256);

        if (sent == 0) {
            var noOwnContentOutcome = startLine > 0 ? ImportOutcome.Resumed : ImportOutcome.Skipped;
            return new ImportSessionResult(noOwnContentOutcome, SentChildContent: sentChildContent);
        }

        var outcome = startLine > 0 ? ImportOutcome.Resumed : ImportOutcome.Loaded;
        return new ImportSessionResult(outcome, SentChildContent: sentChildContent);
    }

    internal const string StandaloneStatusKey         = "StandaloneStatus";
    internal const string StandaloneResumeFromLineKey = "StandaloneResumeFromLine";

    /// <summary>A Cursor subagent child correlated to a parent: its own session id (used as the
    /// AgentSubsession agent id), its transcript path, and the parent's declared subagent_type.
    /// <paramref name="UnderParent"/> marks a transcript in the parent's <c>subagents/</c> directory: it is never
    /// discovered as a session of its own, so it travels with its parent rather than being pruned from the plan.
    /// <paramref name="Mark"/> is the ledger's mark for its stream while the file still holds the lines it covers.</summary>
    internal sealed record CursorSubagentChild(
        string SessionId, string TranscriptPath, string? SubagentType, bool UnderParent = false, TranscriptImportMark? Mark = null);

    /// <summary>
    /// Stamps subagent correlation onto a session's SourceMeta (SourceMeta is read-only, so every
    /// session gets a fresh copy). Children carry <c>IsSubagentChild</c> + <c>ParentSessionId</c>
    /// (the parent id lets <see cref="ImportCommand"/> reconcile an orphaned child
    /// to standalone when the parent isn't itself part of this run's plan) so their own import
    /// no-ops (unless reconciled); parents carry <c>SubagentChildren</c> so they import them inline.
    /// Every classification also carries <c>QuarantineIdentity</c> so
    /// <see cref="ImportSessionAsync"/> can re-check <see cref="CursorMarkers.IsQuarantined"/>
    /// FRESH immediately before any lifecycle/transcript delivery (the family identity itself is
    /// stable for the run; only the quarantine STATE needs a live re-check, since the live
    /// watcher's runtime rewrite guard can trip at any moment between classification and import).
    /// </summary>
    static IReadOnlyDictionary<string, object?> StampSubagentMeta(
        IReadOnlyDictionary<string, object?>                       src,
        string                                                     sessionId,
        string                                                     quarantineIdentity,
        Dictionary<string, CursorSubagentCorrelator.SubagentLink>  links,
        Dictionary<string, List<CursorSubagentChild>>              childrenByParent,
        TranscriptImportMark?                                     resumeMark
    ) {
        var d = new Dictionary<string, object?>(src) { ["QuarantineIdentity"] = quarantineIdentity };
        if (resumeMark is { PrefixSha256: not null }) {
            d["ImportPrefixLines"] = resumeMark.Lines;
            d["ImportPrefixSha256"] = resumeMark.PrefixSha256;
        }
        if (links.TryGetValue(sessionId, out var link)) {
            d["IsSubagentChild"] = true;
            d["ParentSessionId"] = link.ParentSessionId;
        }
        if (childrenByParent.TryGetValue(sessionId, out var kids)) d["SubagentChildren"] = kids;
        return d;
    }

    /// <summary>
    /// Every session id → transcript path found directly under ONE workspace's
    /// <c>agent-transcripts/</c> directory — no <c>--session</c>/<c>--cwd</c>/<c>--since</c>/scope
    /// filtering, cheap local file reads only. Widens the subagent correlator's input so a
    /// filtered/scoped import still sees a session's parent/siblings for correlation even when
    /// they fall outside this run's classify slice. Mirrors the per-workspace walk in
    /// <see cref="DiscoverAsync"/> minus the filters.
    /// </summary>
    IReadOnlyDictionary<string, string> DiscoverSameWorkspaceSessionPaths(string sanitizedDir, CancellationToken ct) {
        var map            = new Dictionary<string, string>(StringComparer.Ordinal);
        var transcriptsDir = Path.Combine(_projectsDir, sanitizedDir, "agent-transcripts");

        if (!Directory.Exists(transcriptsDir)) return map;

        try {
            foreach (var sessionDir in Directory.EnumerateDirectories(transcriptsDir)) {
                ct.ThrowIfCancellationRequested();
                try {
                    var sessionDirName = Path.GetFileName(sessionDir);
                    var jsonl          = Path.Combine(sessionDir, sessionDirName + ".jsonl");

                    if (!File.Exists(jsonl)) continue;

                    map[NormalizeCursorSessionId(sessionDirName)] = jsonl;
                } catch (Exception ex) when (ex is not OperationCanceledException) {
                    // A hostile/inaccessible session subtree must not abort the whole scan.
                }
            }
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            // A hostile/inaccessible workspace subtree must not abort the whole scan.
        }

        return map;
    }

    /// <summary>
    /// resolves the FAMILY (quarantine) identity for <paramref name="sessionId"/>:
    /// its correlated parent's id when <paramref name="subagentLinks"/> (computed from THIS batch's
    /// discovered sessions) has a link, falling back to the persisted
    /// <see cref="CursorLiveSubagentLinker"/> marker — written independently by the LIVE hook
    /// dispatcher at the child's own <c>sessionStart</c>, so it resolves the same parent even when
    /// the parent transcript is inaccessible or missing and the in-batch correlator has nothing to
    /// correlate against. A <c>--session &lt;child&gt;</c> filter alone does not cause that: the
    /// same-workspace scan still feeds the parent to the correlator. Falls back to the session's own id when neither source has a link
    /// (a genuine top-level session, or one never seen live and whose parent transcript isn't in
    /// this batch either — an inherent limitation the marker fallback can't close).
    /// </summary>
    internal static string ResolveQuarantineIdentity(
        ConfigRoot                                                 config,
        string                                                     sessionId,
        IReadOnlyDictionary<string, CursorSubagentCorrelator.SubagentLink> subagentLinks
    ) {
        if (subagentLinks.TryGetValue(sessionId, out var ownLink)) return ownLink.ParentSessionId;

        return CursorLiveSubagentLinker.TryLoadLink(config, sessionId) is { } marker
            ? marker.ParentSessionId
            : sessionId;
    }

    /// <summary>
    /// Ingests one Cursor subagent child under its parent's <c>AgentSubsession</c> stream: subagent-start,
    /// transcript batches from the subsession watermark, subagent-stop, before the parent's session-end.
    /// The child gets no standalone lifecycle, so it never becomes a top-level session. A missing child
    /// transcript is skipped, not fatal.
    /// <para><c>SentContent</c> tells the caller new child bytes were posted even when the parent sent
    /// nothing. A full resend after a failed watermark probe counts as sent, because the child may really
    /// be new; the cost is a cosmetic double count for a complete child.</para>
    /// </summary>
    async Task<(bool Success, bool SentContent)> SendSubagentLifecycleAsync(
            string            parentSessionId,
            CursorSubagentChild child,
            ImportContext     ctx,
            string            quarantineIdentity,
            CancellationToken ct
        ) {
        if (string.IsNullOrEmpty(child.TranscriptPath) || !File.Exists(child.TranscriptPath))
            return (true, false); // missing child transcript — skip, non-fatal

        // never start a NEW child under a family that is
        // ALREADY quarantined by the time its turn comes up in the parent's loop. Without this, a
        // quarantine tripped by some earlier child's own delivery (or any other concurrent trip —
        // the live watcher runs alongside this import) still let every LATER child's subagent-start
        // post, since nothing here re-checked the marker before that first POST. Throwing the same
        // typed exception the transcript-delivery abort below throws lets the caller's loop (in
        // ImportSessionAsync) route this through the identical best-effort close-and-fail contract.
        if (_markers.IsQuarantined(quarantineIdentity)) {
            throw new SessionImporter.TranscriptDeliveryAbortedException();
        }

        var agentId      = child.SessionId; // the child session id doubles as the subagent id
        var subagentType = string.IsNullOrEmpty(child.SubagentType) ? "task" : child.SubagentType!;

        // subagent-start on the parent stream (creates AgentSubsession-{parent}-{child}).
        var startOk = await Client(ctx.HttpClient, ctx.BaseUrl).PostSyntheticHookAsync("subagent-start",
            SubagentHookPayloads.Start(parentSessionId, agentId, subagentType, child.TranscriptPath, strict: true), ct);
        if (!startOk) return (false, false);

        // Resume from the subsession watermark (AgentSubsession-{parent}-{child}) so a re-import
        // doesn't repost the full child transcript every time. Fail-open to a full send.
        //
        // a fail-open resend (the probe itself threw — e.g. a
        // transient 5xx) resets startLine to 0 and reposts the WHOLE child. That resend is
        // INDETERMINATE — it MAY be a duplicate of an already-complete child, or it MAY be
        // genuinely new content that a transient probe failure prevented us from resuming
        // correctly. Treating probe failure as proof of "no new content" would report a real new
        // child attached to an AlreadyLoaded parent as no content sent. So probe failure alone is
        // not a reason to suppress SentContent below — content actually posted is counted, whether
        // or not the watermark was known. Privatization does not depend on SentContent.
        //
        // Before falling open, give a status-bearing 5xx/408 one extra local re-attempt (2
        // attempts total, fixed, no added backoff) via FetchServerLastLineWithCappedRetryAsync —
        // a single transient 500 no longer skips straight to fail-open on the first failure.
        // Statusless transport failures (already retried inside GetWithRetryAsync) and 429 (a
        // rate-limit signal) are excluded from this outer retry and still fail open on the
        // first attempt. Cancellation is never treated as a transient failure — it propagates
        // immediately.
        var startLine = 0;
        TranscriptImportMark? resumeMark = null;
        try {
            if (await FetchServerLastLineWithCappedRetryAsync(
                    probeCt => Client(ctx.HttpClient, ctx.BaseUrl).FetchServerWatermarkAsync(parentSessionId, probeCt, agentId), ct
                ) is { } watermark) {
                // The watermark counts only lines that produced an event, so a tail the server ignores reads as unsent
                // until a mark taken at this same watermark says an earlier import sent it.
                resumeMark = child.Mark is { } mark && mark.Watermark == watermark && mark.Lines > watermark ? mark : null;
                startLine  = resumeMark?.Lines ?? watermark + 1;
            }
        } catch (OperationCanceledException) {
            throw;
        } catch {
            startLine  = 0;
            resumeMark = null;
        }

        var completeLines = new StrongBox<int>();
        // The mark was checked against the file while classifying; a prefix changed since aborts rather than skips it.
        using var fingerprint = new TranscriptImportFingerprint(resumeMark?.Lines ?? 0, resumeMark?.PrefixSha256);
        int childSent;
        try {
            // failOnError: fail-closed like the parent lifecycle — a rejected/failed child
            // transcript POST must abort so the parent import fails and a re-run repairs it,
            // rather than leaving an empty completed subagent while reporting success.
            //
            // abortDelivery closes over the SAME
            // already-resolved quarantineIdentity as the parent's own send (no extra correlator
            // work), so a quarantine tripping mid-child-transcript also aborts the remaining
            // child batches, not just the parent's.
            childSent = await SessionImporter.SendTranscriptBatches(
                httpClient:    ctx.HttpClient,
                baseUrl:       ctx.BaseUrl,
                sessionId:     parentSessionId,
                filePath:      child.TranscriptPath,
                agentId:       agentId,
                startLine:     startLine, time: _time,
                vendor:        Vendor,
                progress:      ctx.Progress,
                failOnError:   true,
                abortDelivery: () => _markers.IsQuarantined(quarantineIdentity),
                completeLines: completeLines,
                fingerprint:   fingerprint);
        } catch (SessionImporter.TranscriptDeliveryAbortedException) {
            // a quarantine trip during THIS child's own
            // transcript delivery must propagate to the caller's close-and-fail path, not collapse
            // into the same bare `false` an ordinary POST failure returns below. A `false` here
            // returned Failed from ImportSessionAsync WITHOUT ever posting the parent's best-effort
            // session-end, even though this child's subagent-start had already landed — leaving the
            // parent/subsession stuck Active forever (the quarantine marker makes the next run Skip
            // at preflight instead of repairing it).
            throw;
        } catch {
            return (false, false);
        }

        var stopOk = await Client(ctx.HttpClient, ctx.BaseUrl).PostSyntheticHookAsync("subagent-stop",
            SubagentHookPayloads.Stop(parentSessionId, agentId, subagentType, child.TranscriptPath, strict: true), ct);

        // A child with no mark is marked even when the server already held every line, so the next run can tell.
        if (stopOk && (childSent > 0 || resumeMark is null) && completeLines.Value > 0 && ctx.TranscriptLedger is { } ledger)
            await ledger.RecordAsync(ctx.HttpClient, ctx.BaseUrl, parentSessionId, completeLines.Value, ct, fingerprint.Sha256, agentId, finished: true);

        // Whether the probe succeeded (known watermark) or failed (fail-open full resend), any
        // lines actually POSTED count as SentContent: a probe failure is indeterminate, never a
        // "definitely no new content" verdict — see the fail-open comment above. The trade-off is
        // in the counts only: an already-complete child that gets fail-open-resent also reports
        // SentContent=true, which can double-count its AlreadyLoaded parent (Loaded +
        // AlreadyLoaded buckets). Privatization does not read SentContent.
        return (stopOk, stopOk && childSent > 0);
    }

    internal static JsonObject BuildSessionStartPayload(
        string sessionId, string? workspaceFolder, string transcriptPath, DateTimeOffset? startedAt,
        JsonObject? repository = null
    ) {
        var payload = new JsonObject {
            ["hook_event_name"]     = "sessionStart",
            ["session_id"]          = sessionId,
            ["transcript_path"]     = transcriptPath,
            ["is_background_agent"] = false,
        };
        if (workspaceFolder is not null) {
            payload["workspace_roots"] = new JsonArray(workspaceFolder);
        }
        // git-detected repo (owner/repo/branch/...) so the server emits
        // RepositoryDetected for historical/backfilled Cursor sessions.
        if (repository is not null) {
            payload["repository"] = repository;
        }
        // server prefers started_at over UtcNow when present, so
        // historical sessions surface with their real start time. Use an
        // ISO-8601 round-trip ("O") string — DateTimeOffset? on the server
        // record deserialises that shape directly.
        if (startedAt is { } ts) {
            payload["started_at"] = ts.ToString("O");
        }
        payload["origin"] = ImportOrigins.Historical;
        return payload;
    }

    static JsonObject BuildSessionEndPayload(
        string sessionId, string transcriptPath, long? durationMs, DateTimeOffset? endedAt
    ) {
        var payload = new JsonObject {
            ["hook_event_name"] = "sessionEnd",
            ["session_id"]      = sessionId,
            ["reason"]          = "historical-import",
            ["transcript_path"] = transcriptPath,
        };
        if (durationMs is { } d) {
            payload["duration_ms"] = d;
        }
        if (endedAt is { } ts) {
            payload["ended_at"] = ts.ToString("O");
        }
        payload["origin"] = ImportOrigins.Historical;
        return payload;
    }

    static (DateTimeOffset? Created, DateTimeOffset? Modified) TryGetTranscriptTimes(string transcriptPath) {
        try {
            return (File.GetCreationTimeUtc(transcriptPath), File.GetLastWriteTimeUtc(transcriptPath));
        } catch {
            return (null, null);
        }
    }

    RoutedImportClient Client(HttpClient http, string baseUrl) => new(http, _time, baseUrl);

    /// <summary>
    /// Single-pass read returning the largest line index of a non-blank line
    /// (matches the server's <c>last_line_number</c> convention — only non-blank
    /// lines get accepted and counted) and the non-blank line count for
    /// <c>--min-lines</c> filtering.
    /// </summary>
    static async Task<bool> AnyChildPastItsMarkAsync(List<CursorSubagentChild> children, CancellationToken ct) {
        foreach (var child in children) {
            if (!child.UnderParent || child.TranscriptPath.Length == 0) continue;

            int? lastLine;
            try {
                (lastLine, _) = await ReadTranscriptStatsAsync(child.TranscriptPath, ct);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                continue;
            }

            if (lastLine is { } last && (child.Mark is not { } mark || mark.Lines <= last)) return true;
        }

        return false;
    }

    static async Task<(int? LastNonBlankIndex, int NonBlankCount)> ReadTranscriptStatsAsync(
        string transcriptPath, CancellationToken ct
    ) {
        await using var stream = new FileStream(transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var       reader = new StreamReader(stream);

        int? lastIdx = null;
        var  count   = 0;
        var  lineIdx = 0;

        while (await reader.ReadLineAsync(ct) is { } line) {
            if (!string.IsNullOrWhiteSpace(line)) {
                lastIdx = lineIdx;
                count++;
            }
            lineIdx++;
        }
        return (lastIdx, count);
    }

    /// <summary>
    /// A small, fixed 2-attempt cap around a watermark-probe call. Retries ONLY a
    /// status-bearing 5xx or 408 (Request Timeout) response — a single transient 500 no longer
    /// skips straight to the caller's fail-open path on the first failure. Two categories are
    /// explicitly excluded from this outer re-attempt: statusless transport failures (a
    /// network-level <see cref="HttpRequestException"/> with no <c>.StatusCode</c> — these
    /// already had their own exponential-backoff retry inside <c>GetWithRetryAsync</c>'s inner
    /// loop, so a second full retry cycle would double an already-exhausted budget for no
    /// reason to expect a different outcome), and 429 (Too Many Requests — a rate-limit signal,
    /// not a transient blip; immediately retrying it is the wrong response). No additional
    /// backoff is added beyond <c>GetWithRetryAsync</c>'s own per-attempt retry loop. Cancellation
    /// propagates immediately and is never treated as a transient failure to retry. After both
    /// attempts are exhausted (or on a non-retryable failure), the exception propagates to the
    /// caller's existing fail-open handling, unchanged by this cap.
    ///
    /// <paramref name="probe"/> is a delegate (rather than concrete HttpClient/url parameters) so
    /// this pure retry-decision shell is directly, deterministically unit-testable.
    /// </summary>
    internal static async Task<int?> FetchServerLastLineWithCappedRetryAsync(
            Func<CancellationToken, Task<int?>> probe, CancellationToken ct
        ) {
        try {
            return await probe(ct);
        } catch (OperationCanceledException) {
            throw;
        } catch (HttpRequestException ex) when (IsRetryableWatermarkProbeStatus(ex.StatusCode)) {
            return await probe(ct);
        }
    }

    /// <summary>
    /// True for a status-bearing 5xx or 408 — the only categories the 2-attempt cap retries.
    /// A null status (statusless transport failure) and 429 both return false.
    /// </summary>
    internal static bool IsRetryableWatermarkProbeStatus(HttpStatusCode? statusCode) =>
        statusCode is { } code && ((int)code >= 500 && (int)code <= 599 || code == HttpStatusCode.RequestTimeout);

    IReadOnlyDictionary<string, string?> BuildSanitizedToFolderMap() {
        // EncodeWorkspacePath is lossy — "/foo/bar" and "/foo-bar" both encode
        // to "foo-bar". When two distinct workspaces collide on the same
        // sanitized key we can't tell which one a given JSONL session belongs
        // to, so we mark the key ambiguous (null) and let discovery treat the
        // affected sessions as having no resolvable cwd. Picking one
        // arbitrarily would misattribute git owner+repo and risk applying the
        // wrong excluded-repo gating.
        var map = new Dictionary<string, string?>(StringComparer.Ordinal);

        if (!Directory.Exists(_workspaceStorageDir)) return map;

        foreach (var subdir in Directory.EnumerateDirectories(_workspaceStorageDir)) {
            var wsJson = Path.Combine(subdir, "workspace.json");
            if (!File.Exists(wsJson)) continue;

            string? folder;
            try {
                using var doc = JsonDocument.Parse(File.ReadAllText(wsJson));
                folder = doc.RootElement.TryGetProperty("folder", out var f) ? f.GetString() : null;
            } catch {
                continue;
            }

            if (folder is null) continue;

            // Separator-normalize only (see NormalizeForComparison): NOT
            // Path.GetFullPath, which injects the current drive for driveless
            // rooted paths on Windows and breaks the sanitized-key match.
            var normalized = NormalizeForComparison(StripFileUri(folder));

            var sanitized = EncodeWorkspacePath(normalized);

            if (map.TryGetValue(sanitized, out var existing)) {
                // Already ambiguous (null) — leave it. Otherwise: if the new
                // folder matches the existing one (case-insensitive on
                // macOS/Windows), keep the existing entry; if it differs,
                // collapse to ambiguous.
                if (existing is not null && !existing.Equals(normalized, ImportPaths.PathComparison)) {
                    map[sanitized] = null;
                }
            } else {
                map[sanitized] = normalized;
            }
        }

        return map;
    }

    static string StripFileUri(string uri) {
        if (!uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return uri;

        var path = uri["file://".Length..];

        // Windows: file:///C:/foo → /C:/foo → C:/foo
        if (path.StartsWith('/') && path.Length > 2 && path[2] == ':') {
            path = path.TrimStart('/');
        }

        return Uri.UnescapeDataString(path);
    }
}

