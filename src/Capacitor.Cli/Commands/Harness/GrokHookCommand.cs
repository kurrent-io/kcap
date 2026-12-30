using System.Globalization;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Grok;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Harness.Grok;
using Capacitor.Cli.Recording.PrDetection;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Recording.Harness.Grok;
using Capacitor.Cli.Workspace;
using Capacitor.Cli.Core.Workspace;

namespace Capacitor.Cli.Commands.Harness;

/// <summary>
/// <c>kcap hook --grok</c>, run by Grok Build for the events <see cref="GrokHooksInstaller"/> registers.
/// SessionStart registers the session, Stop re-arms capture, and SessionEnd lets the watcher drain a unified session.
/// </summary>
/// <remarks>
/// Grok reads a passive hook's exit code and nothing else, and a non-zero exit from Stop could hold the
/// turn open, so this always exits 0 and writes nothing to stdout.
/// </remarks>
sealed class GrokHookCommand(
        ConfigRoot config, ProfileContext profiles, HookClock clock, UserHome home,
        HarnessRegistry harnesses, ICapacitorHttpClient http, WatcherManager watchers, GitProviderRouter router) {
    readonly AgentHookPoster _poster = new(config, profiles, http, watchers, clock.Time);

    string Url => profiles.Resolution.ServerUrl!;

    public async Task<int> Handle(TextReader stdin) {
        var body = await stdin.ReadToEndAsync();

        JsonNode? node;
        try { node = JsonNode.Parse(body); } catch { return 0; }
        if (node is null) return 0;

        try {
            await DispatchAsync(node);
        } catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException) {
            await Console.Error.WriteLineAsync($"[kcap] Grok Build hook failed: {ex.Message}");
        }

        return 0;
    }

    async Task DispatchAsync(JsonNode node) {
        if (GrokHostedSession.IsDaemonHosted()) return;

        var dashedSessionId = Str(node, "sessionId");
        if (string.IsNullOrEmpty(dashedSessionId) || !Guid.TryParse(dashedSessionId, out var session)) return;

        var sessionId = dashedSessionId.Replace("-", "");
        if (DisabledSessions.IsDisabled(sessionId, config)) return;

        var cwd           = Str(node, "cwd");
        var activeProfile = profiles.Effective;

        if (PathExclusion.IsOutOfScope(cwd, activeProfile?.AllowedPaths, activeProfile?.ExcludedPaths, home)) return;

        var paths = harnesses.Of<GrokHarness>().Paths;
        var named = Str(node, "transcriptPath");
        var legacy = named is not null && GrokLiveTranscript.IsLegacy(named) ? named
            : cwd is null ? null : paths.UpdatesJsonl(cwd, dashedSessionId);
        var transcript = GrokLiveTranscript.Select(config, paths, session, legacy);

        switch (Str(node, "hookEventName")) {
            // Session start carries no transcript path, and a cwd too long to encode resolves only once
            // Grok writes its .cwd file, so the start is posted whether or not the file can be found yet.
            case "session_start":
                if (Str(node, "source") is "load" or "resume")
                    HandedSessionEndRequest.DiscardForResume(WatcherPaths.FromEnvironment(config), sessionId, Url);
                await StartRecording(node, sessionId, cwd, activeProfile, transcript);
                break;
            case "stop" when transcript is not null && !watchers.IsWatcherAlive(sessionId):
                await EnsureWatcher(sessionId, transcript, cwd, skipTitle: true);
                break;
            case "session_end" when paths.HasUnifiedSession(session) && transcript is not null:
                await HandOffEnd(node, sessionId, cwd, transcript);
                break;
        }
    }

    async Task HandOffEnd(JsonNode node, string sessionId, string? cwd, string transcriptPath) {
        if (!HookHttp.IsPostable(Url)) return;

        var forwarded = new JsonObject {
            ["hook_event_name"] = "SessionEnd",
            ["session_id"] = sessionId,
            ["cwd"] = cwd ?? "",
            ["home_dir"] = home.Path,
            ["reason"] = Str(node, "reason") ?? "other",
            ["ended_at"] = (Timestamp(node) ?? clock.Time.GetUtcNow()).ToString("O"),
        };

        // Publish before probing the watcher. Windows shutdown can finish while the hook is still running.
        var watcherPaths = WatcherPaths.FromEnvironment(config);
        var handedAt = clock.Time.GetTimestamp();
        HandedSessionEndRequest.Write(watcherPaths, sessionId, forwarded.ToJsonString(), Url, vendor: "grok");
        await EnsureWatcher(sessionId, transcriptPath, cwd, skipTitle: true);

        while (OperatingSystem.IsWindows() && clock.Time.GetElapsedTime(handedAt) < TimeSpan.FromSeconds(4)
               && HandedSessionEndRequest.Outstanding(watcherPaths, sessionId))
            await Task.Delay(TimeSpan.FromMilliseconds(100), clock.Time);
    }

    async Task StartRecording(JsonNode node, string sessionId, string? cwd, Profile? activeProfile, string? transcriptPath) {
        var forwarded = new JsonObject {
            ["hook_event_name"] = "SessionStart",
            ["session_id"]      = sessionId,
            ["cwd"]             = cwd ?? "",
            ["home_dir"]        = home.Path,
        };

        if ((Str(node, "workspaceRoot") ?? (cwd is null ? null : GitRepository.FindRoot(cwd))) is { } root) forwarded["workspace_root"] = root;
        if (Timestamp(node) is { } startedAt) forwarded["started_at"]         = startedAt.ToString("O");
        if (activeProfile?.DefaultVisibility is { } visibility) forwarded["default_visibility"] = visibility;
        SessionStartInventory.StampRecording(forwarded, config, harnesses, HarnessId.Grok, transcriptPath);

        var enriched = await RepositoryDetection.EnrichWithRepositoryInfo(router, config, forwarded.ToJsonString(), clock.Time);

        if (await RepoExclusion.IsOutOfScopeAsync(router, config, enriched,
                                                  activeProfile?.AllowedRepos, activeProfile?.ExcludedRepos, clock.Time)) {
            DisabledSessions.Exclude(sessionId, config);
            return;
        }

        await new WorkspaceSpanHook(config, profiles, http, clock.Time).OpenAsync(sessionId, cwd, WorkspaceOpen.Turn, WorkspaceSpanHook.StartBudget, drain: false);

        var outcome = await _poster.PostOrSpoolAsync("session-start/grok", enriched, "grok-hook",
            new HookSpool(config, clock.Time, Url), sessionId, route: "session-start/grok");

        // A refused start leaves the session unrecorded, so a later Stop must not start capturing it.
        if (outcome == HookPostOutcome.Failed) DisabledSessions.Exclude(sessionId, config);
        if (!AgentHookPoster.ShouldSpawnAfter(outcome, Url) || transcriptPath is null) return;

        // A resumed session already has its title.
        await EnsureWatcher(sessionId, transcriptPath, cwd, skipTitle: Str(node, "source") is "load" or "resume");
    }

    Task EnsureWatcher(string sessionId, string transcriptPath, string? cwd, bool skipTitle) =>
        watchers.EnsureWatcherRunning(sessionId, transcriptPath,
            agentId: null, sessionIdOverride: null, cwd: cwd, skipTitle: skipTitle, vendor: "grok");

    static DateTimeOffset? Timestamp(JsonNode node) =>
        Str(node, "timestamp") is { } s
     && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var ts)
            ? ts
            : null;

    static string? Str(JsonNode node, string field) =>
        node[field] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
