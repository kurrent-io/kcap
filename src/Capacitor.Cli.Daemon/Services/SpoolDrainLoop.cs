using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Workspace;
using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Core.Harness.Cursor;
using Microsoft.Extensions.Logging;

using Capacitor.Cli.Recording;
using Capacitor.Cli.Recording.Capture;
using Capacitor.Cli.Recording.Harness.Copilot;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// Daemon-side periodic drain of the cross-vendor lifecycle + transcript spools.
///
/// <para>Complements the per-invocation drain wired into the CLI's <c>case "hook":</c> entry point
/// (<c>AgentHookPoster.DrainSpoolsAsync</c>): that only runs when a `kcap` process is invoked at all.
/// Several backlog-producing paths never fire a fresh hook process for the affected session —
/// Kiro/OpenCode's watcher-owned session-end (no session-end hook exists; the watcher detects the
/// vendor process exiting) and a GUI host's idle/parent-exit session-end (Antigravity/Codex desktop) —
/// so without an independent periodic sweep a backlog left over from an outage could sit spooled
/// indefinitely once the host stops firing hooks for that session. The daemon is long-running, so a
/// ~60s <see cref="PeriodicTimer"/> tick is a natural, self-throttling place for this.</para>
///
/// <para>Deliberately does NOT reuse <c>AgentHookPoster.DrainSpoolsAsync</c> (CLI-project-only,
/// `Capacitor.Cli.Commands`) — the daemon doesn't reference the CLI's exe project (and shouldn't: two
/// AOT exes referencing each other as libraries risks a duplicate-entry-point/bloated-trim-graph mess).
/// It composes the same Core primitives (<see cref="HookSpool"/>, <see cref="TranscriptSpool"/>,
/// <see cref="LifecycleSpoolDrain"/>) directly, and — mirroring the CLI's own
/// generate_whats_done wiring — passes the daemon's OWN pre-existing
/// <c>AgentOrchestrator.SpawnWhatsDoneGenerator</c> as the callback (the daemon already duplicates
/// that "spawn `kcap generate-whats-done`" subprocess logic rather than sharing
/// <c>WatcherManager</c>, for the same decoupling reason).</para>
/// </summary>
internal sealed class SpoolDrainLoop {
    readonly TimeProvider              _time;
    readonly ConfigRoot                _configRoot;
    readonly ICapacitorHttpClient      _http;
    readonly string                    _baseUrl;
    readonly HookSpool                 _lifecycle;
    readonly TranscriptSpool           _transcript;
    readonly ILogger                   _logger;
    readonly Action<string>?           _onWhatsDoneRequested;
    readonly CursorMarkers            _markers;

    // One tick's whole allowance: auth + every drain POST. Short because a tick that overruns the
    // timer's period just queues the next one behind it.
    static readonly TimeSpan Budget = TimeSpan.FromSeconds(3);

    public SpoolDrainLoop(
            ConfigRoot           configRoot,
            ICapacitorHttpClient http,
            string               baseUrl,
            HookSpool            lifecycle,
            TranscriptSpool      transcript,
            ILogger              logger,
            TimeProvider         time,
            Action<string>?      onWhatsDoneRequested = null
        ) {
        _time                 = time;
        _configRoot           = configRoot;
        _http                 = http;
        _markers              = new CursorMarkers(configRoot, time);
        _baseUrl              = baseUrl;
        _lifecycle            = lifecycle;
        _transcript           = transcript;
        _logger               = logger;
        _onWhatsDoneRequested = onWhatsDoneRequested;
    }

    /// <summary>
    /// Total — never throws (modulo outer cancellation, which is expected at shutdown). Runs as an
    /// unobserved background Task; if a tick faulted the loop would die silently and the daemon would
    /// stop covering the watcher-owned / GUI-idle backlog gap described on the type.
    /// </summary>
    public async Task TickAsync(CancellationToken ct) {
        try {
            _lifecycle.DeleteExpired();
            _transcript.DeleteExpired();
            HandedSessionEndSweep.SpoolDue(WatcherPaths.FromEnvironment(_configRoot), _lifecycle, _baseUrl, DaemonStore.FromEnvironment(), _time,
                new AgentSessionNotes(_configRoot));

            // Spools only, so it needs no credential; the workspace drain posts what it closed.
            await CopilotSpanClose.CloseDueAsync(WatcherPaths.FromEnvironment(_configRoot), _lifecycle, _baseUrl, _time, async (owed, run) => {
                var store = new WorkspaceSpanStore(_configRoot, _baseUrl, new WorkspaceSpool(_configRoot, _baseUrl, _time),
                    new WorkspaceSnapshotter(new WorkspaceGit(_time), _time), _time);
                await store.EndSessionAsync(owed, Budget, run);
                return !store.Holds(owed, run);
            }, budget: Budget);
            CopilotPendingEnd.SpoolDue(WatcherPaths.FromEnvironment(_configRoot), _lifecycle, _baseUrl, _time);

            // Resolved on the loop's own token, not the drain budget: a proactive refresh can take
            // the cross-process lock and a WorkOS round trip well past Budget, and cutting that off
            // early would starve LifecycleSpoolDrain.RunAsync of the allowance it is handed below.
            var (client, status) = await _http.ForHookAsync(ct);

            using (client) {
                if (status is AuthStatus.Expired or AuthStatus.NotAuthenticated or AuthStatus.WrongServer or AuthStatus.UnusableServerUrl) {
                    _logger.LogDebug("Spool-drain tick: auth lapsed — skipping this pass");

                    return;
                }

                using var cap = new CancellationTokenSource(Budget, _time);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, cap.Token);

                await LifecycleSpoolDrain.RunAsync(
                    _configRoot, _markers, client, _baseUrl, _lifecycle, _transcript, currentSessionId: null, Budget, _time,
                    cts.Token,
                    onWhatsDoneRequested: _onWhatsDoneRequested is null ? null : (sid, _) => _onWhatsDoneRequested(sid),
                    onLifecycleOutcome: (route, body, outcome) => CopilotSpanClose.NoteOutcome(WatcherPaths.FromEnvironment(_configRoot), route, body, outcome),
                    holds: (route, body) => CopilotPendingEnd.HeldForWatcher(WatcherPaths.FromEnvironment(_configRoot), route, body, _time),
                    // The capture of the recorder that spooled the tail.
                    decide: ReplayCapture.AsHeld(SecretRedactor.RedactLineWithOutcome, _time),
                    reportNeedsImport: sid => _logger.LogWarning(
                        "Part of a session's transcript was not sent; to send it, run: kcap import --session {SessionId}", sid));

                // Second, so a closed span never takes the lifecycle backlog's budget. A hosted Codex app-server
                // session has no watcher, so this is what posts its spans.
                if (!cts.IsCancellationRequested) {
                    var workspace = new WorkspaceSpool(_configRoot, _baseUrl, _time);
                    if (workspace is { HasPending: true, IsPaused: false })
                        await workspace.DrainIfDueAsync(client, _baseUrl, Budget, cts.Token, sid => DisabledSessions.IsDisabled(sid, _configRoot));
                }
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // Outer cancellation (process shutting down) — let the loop exit.
        } catch (Exception ex) {
            _logger.LogWarning(ex, "Spool-drain tick faulted — continuing loop");
        }
    }
}
