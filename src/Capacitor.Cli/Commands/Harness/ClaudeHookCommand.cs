using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.Policy;
using Capacitor.Cli.SessionStartMemory;
using Capacitor.Cli.Core.Harness;

using Capacitor.Cli.Core.Http;
using Capacitor.Cli.Harness.Claude;
using Capacitor.Cli.Plans;
using Capacitor.Cli.Recording.PrDetection;
using Capacitor.Cli.Recording;
using Capacitor.Cli.Workspace;
using Capacitor.Cli.Core.Workspace;

namespace Capacitor.Cli.Commands.Harness;

/// <summary>
/// Single-binary dispatcher for Claude Code hooks. Claude invokes one
/// CLI entry per session event; this method consolidates the seven
/// historical per-event subcommands (<c>session-start</c>, <c>stop</c>, …)
/// behind one entry point and routes off the <c>hook_event_name</c>
/// in the JSON payload — mirroring <see cref="CodexHookCommand"/> and
/// <see cref="CursorHookCommand"/>.
/// </summary>
public sealed class ClaudeHookCommand(
        ConfigRoot config, ProfileContext profiles, HookClock clock, UserHome home,
        HarnessRegistry harnesses, HostedAgent hosted, ICapacitorHttpClient http, WatcherManager watchers,
        IProcessStarter starter, GitProviderRouter router, WorkingDirectory workdir, AccountStore accounts,
        Func<ProcessIncarnation?>? endingProcess = null, SteeringSocketClient? steering = null) {

    string Url => profiles.Resolution.ServerUrl!;

    // The Claude process a SessionEnd reports, read once and only for a session end.
    readonly Lazy<ProcessIncarnation?> _endingProcess = new(endingProcess ?? ClaudeSessionEndProcess.Current);

    internal Func<string, string?> Env { get; init; } = Environment.GetEnvironmentVariable;

    SessionStartAudience Audience => SessionStartAudience.From(hosted) with { IsHeadless = ClaudeEntrypoint.IsHeadless(Env) };

    // Hard ceiling on the best-effort pre-POST drain (watcher kill + inline transcript
    // drain) for session-end / subagent-stop. Session-end runs in the detached continuation
    // (ClaudeSessionEndHandoff) under HookBudget's 15s, subagent-stop inside the hook; either
    // way a slow or retrying remote call in the drain could consume the whole budget (the HTTP
    // retry helper alone allows up to 30s) and the lifecycle POST would never be sent, leaving
    // the session stuck "Active". 8s leaves ample headroom to send the POST; the server's
    // StopAndDrain + the "kcap import" hint recover the rest.
    static readonly TimeSpan PreHookDrainCap = TimeSpan.FromSeconds(8);

    /// <summary>
    /// What <c>kcap/hooks/hooks.json</c> gives the event, except where the host's own number is not
    /// the useful bound: Claude cancels a synchronous SessionEnd plugin hook after 1.5s whatever its
    /// timeout, and a host that ignores the manifest's <c>async</c> still runs it that way, so its 15s
    /// belongs to the detached continuation (<see cref="Cli.Harness.Claude.ClaudeSessionEndHandoff"/>)
    /// rather than to the hook; and PermissionRequest's is time for the human to answer, not for kcap to spend.
    /// </summary>
    static TimeSpan Ceiling(string? command) => command switch {
        "session-end"   => TimeSpan.FromSeconds(15),
        "session-start" => SessionStartCeiling,
        _               => TimeSpan.FromSeconds(5),
    };

    /// <summary>What a session end may spend closing workspace spans, out of the detached continuation's
    /// budget the session-end POST also needs.</summary>
    static readonly TimeSpan WorkspaceEndCap = TimeSpan.FromSeconds(4);

    static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <summary>The session-start POST and the memory and flows fetches share what is left after
    /// <see cref="HookBudget.Safety"/>; must match the session-start timeout in <c>kcap/hooks/hooks.json</c>.</summary>
    internal static readonly TimeSpan SessionStartCeiling = TimeSpan.FromSeconds(9);

    /// <summary>Tells the hosting daemon the session started, for a launch prompt that may be held on
    /// it, or that a prompt was submitted, which is how it learns a message it typed arrived. Program
    /// runs this beside the side hooks, which are all a prompt runs, and ahead of the claim and the
    /// spool drain, which can spend the whole hook budget and would then drop the notice.</summary>
    public async Task RelayToDaemonAsync(string body) {
        if (hosted.AgentId is null) return;

        string? command, sessionId, cwd;
        try {
            var node = JsonNode.Parse(body);
            command = node?["hook_event_name"]?.GetValue<string>() is { } ev ? ToKebab(ev) : null;
            if (command is not ("session-start" or "user-prompt-submit")) return;

            sessionId = node!["session_id"]?.GetValue<string>()?.Replace("-", "");
            cwd       = node["cwd"]?.GetValue<string>();
        } catch {
            return;
        }

        if (ClaudeHelperRun.IsHelperRun(sessionId, cwd)) return;

        var budget = clock.Budget(Ceiling(command));
        await (command == "session-start"
            ? DaemonBridgeRelay.NotifySessionStartedAsync(hosted, "claude", sessionId, cwd, budget)
            : DaemonBridgeRelay.NotifyInputWaitAsync(hosted, "claude", sessionId, cwd, waiting: false, budget));
    }

    public Task<string> PrepareForDrain(string body) =>
        ClaudeSessionStartClaim.PrepareAsync(body, config,
            () => ProcessHelpers.GetCodingAgentPid("claude", allowFallback: false),
            id => ShouldSuppressCaptureAsync(id, body, "session-start", profiles.Effective,
                clock.Budget(Ceiling("session-start"))));

    /// <param name="passNoticesCapable">The plugin that ran the hook also wires the prompt-time pass-notices hook,
    /// which it says by a flag on its SessionStart command; an older plugin without that hook must not declare it.</param>
    public Task<int> Handle(TextReader stdin, bool passNoticesCapable, TextWriter? stdout = null) {
        var spool = new HookSpool(config, clock.Time, Url);
        spool.DeleteExpired();

        return HandleWithDeps(
            spool,
            stdin,
            () => http.ForHookAsync(),
            stdout,
            passNoticesCapable
        );
    }

    /// <summary>The <c>timeout</c> <c>kcap/hooks/hooks.json</c> gives the synchronous PostToolUse entries and the
    /// pass-notices UserPromptSubmit: they block the agent's tool call or the prompt, so it is shorter than the
    /// other events', and <see cref="HookBudget.Safety"/> comes out of it.</summary>
    static readonly TimeSpan ToolHookCeiling = TimeSpan.FromSeconds(3);

    /// <summary>
    /// <c>kcap hook --claude --plan-read</c>: a synchronous PostToolUse on <c>Read</c>, separate from
    /// the async catch-all because only a synchronous hook's context reaches the agent before its next
    /// step. Asks the server whether the file is a plan the session has not declared, and passes the
    /// answer on as hook context, once per session and document.
    /// </summary>
    public async Task<int> HandlePlanRead(TextReader stdin, TextWriter? stdout = null) {
        HttpClient? client = null;
        try {
            return await HandlePlanReadCore(stdin, async cap => {
                if (!HookHttp.IsPostable(Url)) return null;
                var created = await BoundedAuth.CreateClientWithinAsync(
                    () => http.ForHookAsync(), cap, clock.Time, () => RefreshTokenHandoff.Spawn(config, profiles.Name, starter));
                return client = created?.Client;
            }, stdout);
        } finally {
            client?.Dispose();
        }
    }

    internal async Task<int> HandlePlanReadCore(
            TextReader stdin, Func<TimeSpan, Task<HttpClient?>> clientWithin, TextWriter? stdout = null) {
        try {
            var body = await stdin.ReadToEndAsync();
            if (ClaudePlanRead.Parse(body) is not { } read) return 0;

            var profile = profiles.Effective;
            if (profile?.DisablePlansNudge is true) return 0;
            if (!McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Claude, harnesses, "kcap-plans")) return 0;

            var ledger = new PlanReadNudgeLedger(config);
            if (ledger.WasNudged(read.SessionId, read.Path)) return 0;

            var budget = clock.Budget(ToolHookCeiling);
            if (await ShouldSuppressCaptureAsync(read.SessionId, body, "post-tool-use", profile, budget)) return 0;

            if (await clientWithin(budget.Remaining) is not { } client) return 0;

            using var content = new StringContent(read.ToRequest().ToJsonString(), Encoding.UTF8, "application/json");
            using var resp    = await client.PostOnceAsync($"{Url}/hooks/plan-read", content, clock.Time, budget.Remaining);
            if (!resp.IsSuccessStatusCode) return 0;

            if (ClaudePlanRead.ReadNudge(await resp.Content.ReadAsStringAsync()) is not { } nudge) return 0;

            await (stdout ?? Console.Out).WriteLineAsync(ClaudePlanRead.RenderHookOutput(nudge));
            ledger.Record(read.SessionId, read.Path);
            return 0;
        } catch {
            return 0;
        }
    }

    /// <summary>
    /// <c>kcap hook --claude --pass-notices</c>: a synchronous UserPromptSubmit, asked only for a session whose
    /// SessionStart ack said this server delivers pass notices at its prompts. Every failure emits nothing: the
    /// notice stays in the recipient's inbox, and the prompt must never wait past the client timeout for it.
    /// </summary>
    public async Task<int> HandlePassNotices(TextReader stdin, TextWriter? stdout = null) {
        HttpClient? client = null;
        try {
            return await HandlePassNoticesCore(stdin, async cap => {
                if (!HookHttp.IsPostable(Url)) return null;
                var created = await BoundedAuth.CreateClientWithinAsync(
                    () => http.ForHookAsync(), cap, clock.Time, () => RefreshTokenHandoff.Spawn(config, profiles.Name, starter));
                return client = created?.Client;
            }, stdout);
        } finally {
            client?.Dispose();
        }
    }

    internal async Task<int> HandlePassNoticesCore(
            TextReader stdin, Func<TimeSpan, Task<HttpClient?>> clientWithin, TextWriter? stdout = null) {
        try {
            var body = await stdin.ReadToEndAsync();
            if (ClaudePassNotices.SessionIdOf(body) is not { } sessionId) return 0;
            if (!new PassNoticeSessions(config).IsArmedFor(sessionId, Url)) return 0;
            if (DisabledSessions.IsDisabled(sessionId, config)) return 0;

            var budget = clock.Budget(ToolHookCeiling);
            if (await clientWithin(budget.Remaining) is not { } client) return 0;

            var window = budget.Remaining < ClaudePassNotices.ClientTimeout ? budget.Remaining : ClaudePassNotices.ClientTimeout;
            if (window <= TimeSpan.Zero) return 0;

            using var timeout = new CancellationTokenSource(window, clock.Time);
            using var content = new StringContent(ClaudePassNotices.Request(sessionId), Encoding.UTF8, "application/json");
            using var resp    = await client.PostAsync($"{Url}/hooks/pass-notices", content, timeout.Token);
            if (!resp.IsSuccessStatusCode) return 0;

            var notices = ClaudePassNotices.ReadNotices(await resp.Content.ReadAsStringAsync(timeout.Token));
            if (notices.Count == 0) return 0;

            await (stdout ?? Console.Out).WriteLineAsync(ClaudePassNotices.RenderHookOutput(notices));
            return 0;
        } catch {
            return 0;
        }
    }

    /// <summary>
    /// <c>kcap hook --claude --plan-edit</c>: a synchronous PostToolUse on Claude's file writes. When the
    /// file is a document this session declared, declares it again, so the server's snapshot follows
    /// the file instead of keeping the text it had when it was first declared. Synchronous so a
    /// headless teardown cannot kill the last refresh.
    /// </summary>
    public async Task<int> HandlePlanEdit(TextReader stdin) {
        HttpClient? client = null;
        try {
            return await HandlePlanEditCore(stdin, async cap => {
                if (!HookHttp.IsPostable(Url)) return null;
                var created = await BoundedAuth.CreateClientWithinAsync(
                    () => http.ForHookAsync(), cap, clock.Time, () => RefreshTokenHandoff.Spawn(config, profiles.Name, starter));
                return client = created?.Client;
            });
        } finally {
            client?.Dispose();
        }
    }

    internal async Task<int> HandlePlanEditCore(TextReader stdin, Func<TimeSpan, Task<HttpClient?>> clientWithin) {
        try {
            var body = await stdin.ReadToEndAsync();
            if (ClaudePlanEdit.Parse(body) is not { } edit) return 0;
            var ledger = new DeclaredDocumentLedger(config, clock.Time);
            if (ledger.Find(edit.SessionId, edit.Path, Url) is null) return 0;

            var budget = clock.Budget(ToolHookCeiling);
            if (await ShouldSuppressCaptureAsync(edit.SessionId, body, "post-tool-use", profiles.Effective, budget)) return 0;
            if (await clientWithin(budget.Remaining) is not { } client) return 0;

            using var gate = await ledger.LockAsync(edit.SessionId, edit.Path, budget.Remaining);
            if (gate is null) return 0;
            // Read again under the lock: a declaration that held it may have changed the arguments.
            if (ledger.Find(edit.SessionId, edit.Path, Url) is not { } document) return 0;

            var declaration = McpPlansServer.BuildDeclaration(document.ToArguments(edit.SessionId), document.Cwd, document.RepoRoot);

            using var content = new StringContent(declaration.Body.ToJsonString(), Encoding.UTF8, "application/json");
            using var _       = await client.PostOnceAsync(McpPlansServer.DocumentsUrl(Url), content, clock.Time, budget.Remaining);
            return 0;
        } catch {
            return 0;
        }
    }

    /// <summary>
    /// <c>kcap hook --claude --workspace-span</c>: synchronous entries on UserPromptSubmit, Stop and an
    /// <c>EnterWorktree</c> PostToolUse. Synchronous because a baseline must be taken before the turn's
    /// first tool can edit anything, and its own entry so the catch-all PostToolUse, which is asynchronous,
    /// never opens a span late.
    /// </summary>
    public Task<int> HandleWorkspaceSpan(TextReader stdin) =>
        HandleWorkspaceSpanCore(stdin, new WorkspaceSpanHook(config, profiles, http, clock.Time));

    static string CwdBody(string cwd) => new JsonObject { ["cwd"] = AotJsonString(cwd) }.ToJsonString();

    internal async Task<int> HandleWorkspaceSpanCore(TextReader stdin, WorkspaceSpanHook spans) {
        try {
            var body = await stdin.ReadToEndAsync();
            if (ClaudeWorkspaceSpanEvent.Parse(body) is not { } evt) return 0;
            if (ClaudeHelperRun.IsHelperSessionId(evt.SessionId)) return 0;

            var budget = clock.Budget(Ceiling(evt.Command));
            if (await ShouldSuppressCaptureAsync(evt.SessionId, body, evt.Command, profiles.Effective, budget)) return 0;
            // A worktree the turn moved into is gated on its own path, which the payload's cwd may not name.
            if (evt is { Open: WorkspaceOpen.Join, Dir: { } destination }
             && await IsSessionExcludedAsync(profiles.Effective, CwdBody(destination), budget)) return 0;

            // An open blocks the prompt or the agent's next tool, so it never waits on the server; the
            // turn's Stop and the other hooks' drains post what it closed.
            if (evt.Open is { } mode) await spans.OpenAsync(evt.SessionId, evt.Dir, mode, budget.Remaining, drain: false);
            else await spans.CloseAsync(evt.SessionId, budget.Remaining);

            // After the open: a baseline missed now cannot be taken once the turn edits, while a watcher
            // this prompt runs out of time for is started by the next one.
            if (evt.Open is WorkspaceOpen.Turn) await EnsurePromptWatcherAsync(evt, body, budget);

            return 0;
        } catch {
            return 0;
        }
    }

    /// <summary>Starts the session's watcher when none records it. A SessionStart the host cancels before
    /// it reaches its watcher leaves the session unrecorded, and the prompt is the next hook to see it.
    /// A watcher whose process is up, even one gone quiet, is left to the turn's Stop: reaping it can
    /// outlast the prompt's budget, and a cancel between the stop and the respawn leaves no watcher.</summary>
    async Task EnsurePromptWatcherAsync(ClaudeWorkspaceSpanEvent evt, string body, HookBudget budget) {
        if (ClaudeHelperRun.IsHelperRun(evt.SessionId, evt.Dir) || watchers.PidAlive(evt.SessionId)) return;

        try {
            if (JsonNode.Parse(body)?["transcript_path"]?.GetValue<string>() is not { Length: > 0 } transcriptPath) return;

            await watchers.EnsureWatcherRunning(evt.SessionId, transcriptPath, agentId: null, cwd: evt.Dir, handOffWithin: budget.Remaining);
        } catch { /* fail-open: the next prompt tries again */ }
        HookTiming.Mark("watcher");
    }

    /// <summary>
    /// <c>kcap hook --claude --task-list</c>: a synchronous PostToolUse on writes that may touch a workflow
    /// ledger, on subagent dispatches, and on the kcap-plans writes. While the session has written no kcap
    /// plan tasks a ledger write reminds the agent to keep them, once when the ledger is started and once
    /// when a task is first recorded finished; once it has, each ledger line or dispatch the plan's last
    /// reported state lags is pointed out once. Local only: it blocks the agent's tool call, so it never
    /// waits on the server.
    /// </summary>
    public async Task<int> HandleTaskList(TextReader stdin, TextWriter? stdout = null) {
        try {
            var body = await stdin.ReadToEndAsync();
            if (ClaudeTaskListEvent.Parse(body) is not { } evt) return 0;

            var profile = profiles.Effective;
            if (await ShouldSuppressCaptureAsync(evt.SessionId, body, "post-tool-use", profile, clock.Budget(ToolHookCeiling))) return 0;

            var ledger = new TaskListNudgeLedger(config);
            if (evt.Kind == ClaudeTaskListEvent.Moment.PlanWritten) {
                ledger.RecordPlan(evt.SessionId);
                ledger.SaveTasks(evt.SessionId, evt.PlanTasks, evt.PlanTasksAreWhole);
                return 0;
            }

            if (profile?.DisablePlansNudge is true) return 0;
            if (!McpServerNudgeAvailability.IsRegisteredFor(HarnessId.Claude, harnesses, "kcap-plans")) return 0;

            if (ledger.HasPlan(evt.SessionId)) {
                var lagging = evt.Lagging(ledger.LoadTasks(evt.SessionId))
                    .Where(l => ledger.TryClaimPairing(evt.SessionId, l.Task, l.Move.Status))
                    .ToList();
                if (ClaudeTaskListEvent.PairingNudge(lagging) is not { } pairing) return 0;

                if (!await TryEmitAsync(pairing))
                    foreach (var (move, task) in lagging) ledger.ReleasePairing(evt.SessionId, task, move.Status);
                return 0;
            }

            if (evt.Nudge() is not { } nudge) return 0;
            if (!ledger.TryClaimNudge(evt.SessionId, evt.Kind)) return 0;
            if (!await TryEmitAsync(nudge)) ledger.ReleaseNudge(evt.SessionId, evt.Kind);
            return 0;
        } catch {
            return 0;
        }

        async Task<bool> TryEmitAsync(string context) {
            try {
                await (stdout ?? Console.Out).WriteLineAsync(ClaudeTaskListEvent.RenderHookOutput(context));
                return true;
            } catch {
                return false;
            }
        }
    }

    internal async Task<int> HandleWithDeps(
            HookSpool spool, TextReader stdin,
            Func<Task<AuthAttempt>> clientFactory,
            TextWriter? stdout = null, bool passNoticesCapable = false) {
        string body;
        try { body = await stdin.ReadToEndAsync(); } catch { return 0; }

        var exit = await HandleWithDepsCore(spool, body, clientFactory, stdout, passNoticesCapable);
        if (_endSettled) await EndWorkspaceSpansAsync(body);
        if (_lateDrain is { } late) await FinishLateDrainAsync(late.SessionId, late.Drain);
        return exit;
    }

    /// <summary>A backlog the pre-drain cap cut off, still uploading.</summary>
    (string SessionId, Task Drain)? _lateDrain;

    /// <summary>How long a session end waits for a backlog after posting the end. The upload runs at about fifty
    /// lines a second, so this covers a transcript of tens of thousands of lines.</summary>
    internal static TimeSpan LateDrainCeiling { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>The end is posted on time and the backlog keeps uploading behind it: session end runs detached from
    /// Claude, so nothing kills the drain the cap stopped waiting for, and leaving it would strand the session with a
    /// partial transcript that nothing completes.</summary>
    async Task FinishLateDrainAsync(string sessionId, Task drain) {
        var started = clock.Time.GetTimestamp();
        Task? still;
        try {
            still = await TimeBudget.RunCappedOrRemainAsync(() => drain, LateDrainCeiling, clock.Time);
        } catch (Exception ex) {
            await Console.Error.WriteLineAsync($"[kcap] session-end: the transcript backlog failed after the end was posted ({ex.Message}); recoverable via: kcap import --session {sessionId}");
            return;
        }

        await Console.Error.WriteLineAsync(still is null
            ? $"[kcap] session-end: finished the transcript backlog {clock.Time.GetElapsedTime(started).TotalSeconds:0}s after the end was posted"
            : $"[kcap] session-end: the transcript backlog was still uploading after {LateDrainCeiling.TotalMinutes:0} minutes; recoverable via: kcap import --session {sessionId}");
    }

    /// <summary>Set once this invocation's session end was posted, spooled, or refused for good. Spans close only
    /// after it, so none is ever delivered for a session whose end was lost.</summary>
    bool _endSettled;

    /// <summary>A session's end goes first: it is posted or spooled before the turn's spans are closed, which
    /// runs git over the whole tree. The turn's Stop normally closed them already; this catches a session that
    /// ended mid-turn. Its spans are left for a later hook to post.</summary>
    async Task EndWorkspaceSpansAsync(string body) {
        string? sessionId;
        try {
            var node = JsonNode.Parse(body);
            if (node?["hook_event_name"]?.GetValue<string>() is not { } ev || ToKebab(ev) != "session-end" || node["agent_id"] is not null) return;
            sessionId = node["session_id"]?.GetValue<string>()?.Replace("-", "");
        } catch {
            return;
        }

        if (sessionId is null || ClaudeHelperRun.IsHelperSessionId(sessionId) || SessionEndFence.ShouldHold(hosted, sessionId)) return;

        await new WorkspaceSpanHook(config, profiles, http, clock.Time)
            .EndAsync(sessionId, Min(clock.Budget(Ceiling("session-end")).Remaining, WorkspaceEndCap), drain: false);
    }

    async Task<int> HandleWithDepsCore(
            HookSpool spool, string body,
            Func<Task<AuthAttempt>> clientFactory,
            TextWriter? stdout, bool passNoticesCapable) {

        // Minimal parse (no auth/git) so we can spool AND start the watcher even if client creation hangs.
        string? command = null, sessionId = null, transcriptPath = null, cwd = null, source = null, agentId = null, toolUseId = null, toolName = null;
        JsonNode? toolInput = null;
        try {
            var node = JsonNode.Parse(body);
            var ev   = node?["hook_event_name"]?.GetValue<string>();
            command        = ev is null ? null : ToKebab(ev);
            sessionId      = node?["session_id"]?.GetValue<string>()?.Replace("-", "");
            transcriptPath = node?["transcript_path"]?.GetValue<string>();
            cwd            = node?["cwd"]?.GetValue<string>();
            source         = node?["source"]?.GetValue<string>();
            agentId        = node?["agent_id"]?.GetValue<string>();
            toolUseId      = node?["tool_use_id"]?.GetValue<string>();
            toolName       = node?["tool_name"]?.GetValue<string>();
            toolInput      = node?["tool_input"]?.DeepClone();

            // KCAP_SKIP normally stops kcap's own headless runs before this; the marks hold where the
            // variable does not reach the hook. Ahead of the stamp, which claims the session.
            if (ClaudeHelperRun.IsHelperRun(sessionId, cwd)) return 0;

            // Ahead of both arms below, since each claims the new session before it posts.
            if (node is JsonObject hook && PreviousSession.Stamp(hook, config, () => ProcessHelpers.GetCodingAgentPid("claude", allowFallback: false)))
                body = hook.ToJsonString();

            // The server dates a start it is given no time for when it writes it, and a resume can
            // replay from the spool after its own process started runs the boundary must not reach.
            if (command == "session-start" && source == "resume" && node is JsonObject resumed && resumed["started_at"] is null) {
                resumed["started_at"] = clock.Time.GetUtcNow().ToString("O");
                body = resumed.ToJsonString();
            }
        } catch { /* ignored */ }

        if (command == "session-end" && SessionEndFence.ShouldHold(hosted, sessionId)) return 0;

        // Ahead of the disabled, exclusion and auth gates, each of which can return before HandleCore. A start
        // clears it too: only an accepting ack sets it again.
        if (command is "session-end" or "session-start" && sessionId is not null) new PassNoticeSessions(config).Disarm(sessionId);

        var budget = clock.Budget(Ceiling(command));
        HookTiming.Mark("parse");

        // Ahead of every gate below: the hosting daemon's hints are local, so neither the server's
        // reachability nor the credential may hold them back. They spend this hook's own budget,
        // which the clock has been counting since the process started.
        //
        // Dashless, as NormalizeGuidField leaves the permission hook's agent_id before the bridge
        // stores it; the daemon matches the two exactly.
        var subagentId = agentId?.Replace("-", "");

        // A mod's own call tells the daemon nothing about the agent: relayed, it would show an idle agent working, and
        // its completion, matched by name and input, would withdraw the agent's own prompt for an identical call.
        var agentsCall = !ClaudePluginToolCall.Is(toolUseId);

        // Retiring a held prompt goes first: it and the heartbeat below share this hook's budget
        // and each post caps at 1s, so a wedged bridge must not let the heartbeat starve the notice
        // that frees a prompt the daemon still holds — a stale subagent count instead recovers by
        // its own expiry. A finished tool names itself, with its name and input as well, since
        // Claude's permission prompt carries no tool id; a finished turn covers a terminal deny,
        // which runs no tool; a finished subagent covers its own prompts, since the parent's turn
        // ending says nothing about a background subagent's. A turn's end also frees what the
        // daemon keeps of calls it is still owed, so a steered session sends it too.
        if (command is "post-tool-use" or "post-tool-use-failure" && toolUseId is not null && agentsCall)
            await NotifySettledAsync(toolUseId, subagentId, toolName, toolInput);

        if (command == "stop" && agentId is null)
            await NotifySettledAsync(callId: null, subagent: null);

        if (command == "subagent-stop" && subagentId is not null)
            await NotifySettledAsync(callId: null, subagentId);

        Task NotifySettledAsync(string? callId, string? subagent, string? name = null, JsonNode? input = null) {
            // Claude runs PostToolUse in the background, so the next call's prompt can be raised before this one sends.
            var sentAt = clock.StartedAt.ToUnixTimeMilliseconds();

            return hosted.IsHosted
                ? DaemonBridgeRelay.NotifyToolSettledAsync(hosted, "claude", sessionId, cwd, callId, subagent, budget, name, input, sentAt)
                : steering?.NotifySettledAsync(DaemonBridgeRelay.ToolSettledBody(sessionId, cwd, callId, subagent, name, input, sentAt), budget)
                  ?? Task.CompletedTask;
        }

        // A subagent's hook (agent_id set) runs with the parent's environment but is not the
        // parent's turn: it reports the subagent alive or gone and never touches the parent's
        // wait — a background subagent must not clear a wait the parent just began.
        if (agentsCall && subagentId is not null)
            await DaemonBridgeRelay.NotifySubagentAsync(
                hosted, "claude", sessionId, cwd, subagentId, live: command != "subagent-stop",
                clock.Time.GetUtcNow().ToUnixTimeMilliseconds(), budget);
        else if (agentsCall && command switch { "stop" => true, "pre-tool-use" => false, _ => (bool?) null } is { } waiting)
            await DaemonBridgeRelay.NotifyInputWaitAsync(hosted, "claude", sessionId, cwd, waiting, budget);
        HookTiming.Mark("daemon-relay");

        // The tool events have no server route and no other work, so they end here — after both
        // notices above have had their chance to post.
        if (command is "post-tool-use" or "post-tool-use-failure")
            return 0;

        var clientCap = budget.Remaining;

        // Approval policy is decided before any client exists. The seam only appends its events to
        // the spool, so it needs no server — and routing it through HandleCore would let an
        // unreachable server (or an auth probe over budget) silently disable every deny, since that
        // path returns before HandleCore is ever reached.
        if (command == "pre-tool-use") {
            // Every other decision lane already degrades an unforeseen throw to exit 0. Without the
            // same boundary here a crash exits non-zero, which Claude renders as its opaque
            // hook-error banner — and for a natively auto-allowed tool the deny that never got
            // written lets the call run.
            try {
                if (sessionId is null) return 0;
                // Same two gates the rest of this method honours: a disabled session, and a repo/path
                // the profile excludes — an excluded session is ungoverned because its decisions could
                // not be recorded, and the audit contract is that every engine decision is.
                if (await ShouldSuppressCaptureAsync(sessionId, body, command, profiles.Effective, budget)) return 0;

                var rendered = hosted.IsRendered;

                return await new ClaudePolicySeam(config, clock.Time, new HookSpool(config, clock.Time, Url), PolicyJudgeGateway.ForHook(http, Url, clock.Time))
                    .HandlePreToolUseAsync(body, sessionId, rendered, stdout ?? Console.Out, JudgeShare(budget));
            } catch { return 0; }
        }

        // Skip client construction entirely for an unusable URL, before ANY dispatch, so it folds
        // into the same degraded arm a client-creation timeout already uses — keeping capture and
        // the spool intact without inventing a second disposition for a not-usable AuthAttempt.
        var created = HookHttp.IsPostable(Url)
            ? await BoundedAuth.CreateClientWithinAsync(
                clientFactory, clientCap, clock.Time, () => RefreshTokenHandoff.Spawn(config, profiles.Name, starter))
            : null;
        HookTiming.Mark("auth-client");

        if (created is null) {
            // The degraded arm bypasses HandleCore, so its disabled/exclusion gates must run here.
            var activeProfile = profiles.Effective;
            if (await ShouldSuppressCaptureAsync(sessionId, body, command, activeProfile, budget)) {
                if (command == "session-start" && sessionId is not null) DisabledSessions.Exclude(sessionId, config);
                return 0;
            }

            // Auth/client creation exceeded the hook budget (hung /auth/config or refresh during an
            // outage). The watcher and the spool need no client — start capture and persist the
            // lifecycle event so neither the transcript nor the session record is lost.
            if (command == "session-start" && sessionId is not null && transcriptPath is not null) {
                var isResumeOrCompact = source is not null &&
                    (source.Equals("resume", StringComparison.OrdinalIgnoreCase) ||
                     source.Equals("compact", StringComparison.OrdinalIgnoreCase));
                try {
                    await watchers.EnsureWatcherRunning(sessionId, transcriptPath,
                        agentId: null, cwd: cwd, skipTitle: isResumeOrCompact, handOffWithin: budget.Remaining);
                } catch { /* ignored */ }
            }

            // The freeze is a local file write that needs no client, so it belongs on this arm too:
            // without it the first PreToolUse builds the snapshot against files edited since the
            // session began, and the session is governed by a policy it never started under.
            string? startNotice = command == "session-start"
                ? StartNotice(sessionId is null ? null : FreezePolicySnapshot(sessionId, cwd is null ? null : GitRepository.FindRoot(cwd)))
                : null;

            // Report what the append ACTUALLY did, and only for events that are spoolable at all —
            // announcing "spooled" ahead of the attempt would claim a replay that may never happen.
            var unusableUrl = !HookHttp.IsPostable(Url);
            var reason      = unusableUrl ? "unusable server URL" : "auth/client creation exceeded hook budget";

            if (command == "session-end" && sessionId is not null && watchers.ClaimSessionEnd(sessionId, _endingProcess.Value) is var turn and not SessionEndTurn.Yours) {
                await Console.Error.WriteLineAsync(SessionEndLeftAlone(sessionId, turn, "not spooled"));
                _endSettled = true;
            }
            else if (command is "session-start" or "session-end" && sessionId is not null) {
                var spooled = spool.Append(sessionId, command, NormalizeForSpool(body, command));
                if (command == "session-end") {
                    _endSettled = spooled;
                    if (spooled) watchers.SessionEndPosted(sessionId, _endingProcess.Value);
                }

                await ReportSpoolAsync(spooled, command, sessionId, reason, unusableUrl);
            }
            else if (command == "subagent-stop" && sessionId is not null && agentId is not null) {
                await ReportSpoolAsync(spool.Append(sessionId, "subagent-stop", NormalizeForSpool(body, command)),
                                       "subagent-stop", $"{sessionId}/{agentId}", reason, unusableUrl);
            }
            else if (command == "stop" && sessionId is not null && agentId is null) {
                // Persisted before the journal clear, whose lock wait could otherwise spend what is left of the ceiling.
                var stop = NormalizeForSpool(body, command);
                await ReportSpoolAsync(spool.Append(sessionId, "stop", stop), "stop", sessionId, reason, unusableUrl);
                ClearTurnJournal(stop);
            }
            else if (unusableUrl) {
                await Console.Error.WriteLineAsync(
                    UnusableUrlDiagnostic.Build(profiles.Resolution.Source, Url, $"{command ?? "hook"} dropped (not a spoolable event)"));
            }

            // Nothing else on this arm writes stdout, so the notice is the arm's only object.
            WriteSessionStart(stdout ?? Console.Out, null, startNotice);

            return 0;
        }

        var (client, authStatus) = created.Value;
        try {
            return await HandleCore(client, authStatus, spool, new StringReader(body), stdout, passNoticesCapable);
        } catch (Exception ex) {
            await Console.Error.WriteLineAsync($"[kcap] claude hook failed (fail-open): {ex.Message}");
            return 0;
        } finally {
            client.Dispose();
        }
    }

    // Minimal normalization for an auth-timeout-spooled body: dashless ids (match the server's
    // expected form) and, for session-end, an ended_at stamp so a late replay keeps idempotency and the
    // run identity, so a replay landing after a resume still reads as the predecessor's.
    string NormalizeForSpool(string body, string command) {
        try {
            var node = JsonNode.Parse(body);
            if (node is null) return body;
            NormalizeGuidField(node, "session_id");
            NormalizeGuidField(node, "agent_id");
            if (command == "session-end" && node["ended_at"] is null)
                node["ended_at"] = clock.Time.GetUtcNow().ToString("O");
            if (command == "session-end") SessionEndIncarnation.Stamp(node, hosted);
            // Surface 3: the degraded arm spools via this path and bypasses HandleCore's stamp, so a
            // replayed session-start must still carry the harness inventory (the hook-ingest carrier).
            if (command == "session-start") SessionStartInventory.Stamp(node.AsObject(), config, harnesses, HarnessId.Claude, clock.Time, accounts: accounts);
            DefaultLastAssistantMessage(node, command);
            return node.ToJsonString();
        } catch { return body; }
    }

    // Claude omits the key when a subagent ends on a tool call (SubagentHandback), and the server's
    // stop contract requires it: without one the stop is rejected and the subagent never completes.
    static void DefaultLastAssistantMessage(JsonNode node, string command) {
        if (command == "subagent-stop" && node["last_assistant_message"] is null)
            node["last_assistant_message"] = "";
    }

    // Await repo enrichment but never past the remaining hook budget. If it can't finish in time,
    // proceed with the un-enriched body (repo info still reaches the session via the watcher's own
    // detection) so the bounded POST/spool path is always reached before Claude kills the hook.
    static async Task<string> AwaitEnrichmentWithinBudget(
            Task<string> enrichment, string fallbackBody, TimeSpan budget, TimeProvider time) {
        if (budget <= TimeSpan.Zero) {
            _ = enrichment.ContinueWith(static t => { _ = t.Exception; }, TaskScheduler.Default);
            return fallbackBody;
        }
        var enriched = await enrichment.FinishedWithinAsync(budget, time);
        if (!enriched) {
            _ = enrichment.ContinueWith(static t => { _ = t.Exception; }, TaskScheduler.Default); // observe if it later faults
            return fallbackBody;
        }
        try { return await enrichment; } catch { return fallbackBody; }
    }

    // Repo/path scope gate shared by the main command path and the permission-request watcher
    // self-heal: true when the active profile does not admit this session's repo or cwd (caller
    // should skip capture). The fallback repo detection is budgeted so a slow git/gh probe can't
    // blow the hook deadline. What an unresolved repo then means depends on the lists: with only a
    // denylist it captures, but an allow list does not admit what it cannot place.
    /// <summary>
    /// The disabled-session and repo/path exclusion gates, callable from the degraded path.
    ///
    /// <para>Both live inside <c>HandleCore</c>, which is reached only when a client was created. The
    /// degraded branch spawns a watcher and spools without them — so routing an unusable URL there
    /// unguarded would deterministically capture sessions the user ran `kcap disable` on, or repos
    /// they excluded. That is a privacy regression a fix must not introduce.</para>
    ///
    /// <para>Takes the ALREADY-CANONICAL (dashless) session id: DisabledSessions looks a marker up by
    /// filename with no normalization, while the raw payload id is still dashed. Preserves the
    /// session-end marker cleanup, which a plain boolean would have dropped.</para>
    /// </summary>

    /// <summary>
    /// One honest line for a spool attempt, on the degraded path or after a failed live POST:
    /// "spooled" promises a replay, so it is said only when the append persisted something. An
    /// unusable URL routes through the shared source-aware diagnostic (which names what to fix and
    /// never echoes the URL); a budget overrun keeps its existing wording.
    /// </summary>
    async Task ReportSpoolAsync(bool spooled, string route, string key, string reason, bool unusableUrl) {
        var disposition = spooled
            ? $"{route} spooled, not sent ({key}); will retry on the next kcap hook"
            : $"{route} dropped — the spool write failed ({key})";

        if (unusableUrl) {
            await Console.Error.WriteLineAsync(
                UnusableUrlDiagnostic.Build(profiles.Resolution.Source, Url, disposition));

            return;
        }

        await Console.Error.WriteLineAsync($"[kcap] {disposition} ({reason})");
    }

    // Why a bounded live POST left its payload to the spool: the status it got, or no response at all.
    static string FailureReason(int statusCode) =>
        statusCode == 0 ? "no response within the hook budget" : $"HTTP {statusCode}";

    /// <summary>Why this hook leaves its run's end alone, as the end's record says: the hook log is what a person reads to
    /// explain a session with no end.</summary>
    internal static string SessionEndLeftAlone(string sessionId, SessionEndTurn turn, string left) => turn switch {
        SessionEndTurn.Pending => $"[kcap] session-end {left}: the end of this run of {sessionId} was claimed moments ago and is being posted",
        _                      => $"[kcap] session-end {left}: the end of this run of {sessionId} was posted already, or the session went on in another process",
    };

    internal async Task<bool> ShouldSuppressCaptureAsync(
            string? canonicalSessionId, string body, string? command, Profile? activeProfile, HookBudget budget) {
        if (ClaudeHelperRun.IsHelperSessionId(canonicalSessionId)) return true;

        if (canonicalSessionId is not null && DisabledSessions.IsDisabled(canonicalSessionId, config)) {
            if (command == "session-end") DiscardAtEnd(canonicalSessionId);
            return true;
        }

        return command is not null
            && await IsSessionExcludedAsync(activeProfile, body, budget);
    }

    void ExcludeRun(string body) {
        try {
            if (JsonNode.Parse(body)?["session_id"]?.GetValue<string>() is { } sessionId) DisabledSessions.Exclude(sessionId, config);
        } catch {
            // No id to mark: later hooks re-run the scope probe instead.
        }
    }

    // An exclusion withholds the spans until they are gone, so it lifts only once the discard took them; a person's
    // marker stays whatever the discard does.
    void DiscardAtEnd(string sessionId) {
        if (new WorkspaceSpanHook(config, profiles, http, clock.Time).Discard(sessionId)) DisabledSessions.RemoveExclusion(sessionId, config);
    }

    internal Task<bool> IsSessionExcludedAsync(Profile? profile, string body, HookBudget budget) =>
        SessionScope.IsOutOfScopeAsync(router, config, home, profile, body, clock.Time, budget.Remaining);

    internal async Task<int> HandleCore(HttpClient client, AuthStatus authStatus, HookSpool spool,
        TextReader stdin,
        TextWriter? stdout = null, bool passNoticesCapable = false) {
        // Work the hook started but did not wait for says nothing once it answers: nobody reads the
        // hook's stderr then, and in a shared process the line lands in someone else's.
        var gate     = new Lock();
        var answered = false;
        try {
            return await HandleEventAsync(client, authStatus, spool, stdin, stdout, passNoticesCapable, UntilAnswered);
        } finally {
            lock (gate) answered = true;
        }

        void UntilAnswered(string message) {
            lock (gate) {
                if (!answered) TryWriteDiagnostic(message);
            }
        }
    }

    async Task<int> HandleEventAsync(HttpClient client, AuthStatus authStatus, HookSpool spool,
        TextReader stdin, TextWriter? stdout, bool passNoticesCapable, Action<string> lateDiagnostic) {
        // Hook stdout (the SessionStart hookSpecificOutput envelope / systemMessage nudge) goes to the
        // injected writer when provided, else the process Console. Injecting a writer lets tests capture
        // it WITHOUT redirecting the process-global Console.Out — so a concurrently-running test writing
        // to Console can't leak into the capture (the flake this fixes).
        var writer = stdout ?? Console.Out;
        var body = await stdin.ReadToEndAsync();

        var eventName = ExtractEventName(body);
        string? nativeSessionId = null, payloadCwd = null;
        try {
            var parsed = JsonNode.Parse(body);
            nativeSessionId = parsed?["session_id"]?.GetValue<string>();
            payloadCwd      = parsed?["cwd"]?.GetValue<string>();
        } catch { /* ignored */ }

        // An entry point of its own, so it holds the same line HandleWithDeps does: kcap's own
        // headless runs are never captured.
        if (ClaudeHelperRun.IsHelperRun(nativeSessionId, payloadCwd)) return 0;

        if (eventName is null) {
            Console.Error.WriteLine("kcap hook --claude: missing hook_event_name in payload");
            return 1;
        }

        // Normalize Claude's PascalCase event names to the kebab-case server
        // route convention (`SessionStart` → `session-start`).
        var command = ToKebab(eventName);

        if (command == "session-end" && SessionEndFence.ShouldHold(hosted, nativeSessionId)) return 0;

        // Taken out here, where the event is finally known. Its own rather than the caller's: this is
        // an entry point in its own right, and a budget is nothing but a ceiling read off the shared
        // clock, so both name the same deadline.
        var budget = clock.Budget(Ceiling(command));

        // Ahead of every gate below; only an accepting ack sets it again.
        if (command == "session-start" && nativeSessionId is not null) new PassNoticeSessions(config).Disarm(nativeSessionId.Replace("-", ""));

        // Inject home_dir and the hosted run into all hook payloads, and normalize IDs.
        try {
            var node = JsonNode.Parse(body);

            if (node is not null) {
                NormalizeGuidField(node, "session_id");
                NormalizeGuidField(node, "agent_id");

                node["home_dir"] = home.Path;

                SessionEndIncarnation.Stamp(node, hosted);

                // Surface 3: attach this machine's harness inventory, session-start only (the
                // injections above apply to every event; the inventory is a session-start signal).
                if (command == "session-start") SessionStartInventory.Stamp(node.AsObject(), config, harnesses, HarnessId.Claude, clock.Time, accounts: accounts);

                DefaultLastAssistantMessage(node, command);

                body = node.ToJsonString();
            }
        } catch {
            // Best effort — don't fail the hook if JSON parsing fails.
        }

        // Check if session is disabled — skip all server communication.
        var excludedRun = false;
        try {
            var disabledSessionId = JsonNode.Parse(body)?["session_id"]?.GetValue<string>();

            if (disabledSessionId is not null && DisabledSessions.IsDisabled(disabledSessionId, config)) {
                if (command == "session-end") DiscardAtEnd(disabledSessionId);

                // A hosted agent still needs its permission decision in an excluded run; only a person's disable drops it.
                if (command != "permission-request" || DisabledSessions.IsDisabledByPerson(disabledSessionId, config)) return 0;
                excludedRun = true;
            }
        } catch {
            // Best effort — don't fail if JSON parsing fails.
        }

        // PermissionRequest has its own handler path (daemon bridge / fire-and-forget). The
        // repo/path exclusion gates run further below (AFTER this dispatch), so the watcher
        // self-heal — which would start uploading the transcript — must apply them HERE first;
        // otherwise a permission prompt in an excluded project spawns a watcher that
        // session-start intentionally skipped (data leak). The permission record/long-poll itself
        // is unaffected: hosted agents need the decision regardless of exclusion.
        if (command == "permission-request") {
            var permProfile = profiles.Effective;
            var selfHeal    = !excludedRun && !await IsSessionExcludedAsync(permProfile, body, budget);

            // Read after the watcher self-heal inside Handle, which spends from the same budget.
            return await new PermissionRequestCommand(config, profiles, hosted, http, watchers, clock.Time, steering)
                .Handle(body, selfHeal, stdout, () => JudgeShare(budget));
        }

        // On session-start, clear the last-emitted repo cache so this session always gets a
        // RepositoryDetected event (the dedup cache is per-cwd, but each session needs its own link).
        if (command == "session-start") {
            try {
                var cwdNode = JsonNode.Parse(body)?["cwd"]?.GetValue<string>();

                if (cwdNode is not null) {
                    RepositoryDetection.ClearLastEmitted(config, cwdNode);
                }
            } catch {
                // Best effort
            }
        }

        // Enrich hook payloads with repository info.
        // For session-start, session-end and subagent-stop, defer enrichment so a slow git/gh
        // probe never delays transcript-capture start (watcher-FIRST): session-end/subagent-stop
        // run it in parallel with the watcher kill, and session-start awaits it INSIDE its block
        // after EnsureWatcherRunning. Other commands enrich inline.
        Task<string>? deferredRepoTask = null;

        // detectPullRequest:false everywhere: a live `gh pr view` / `glab` round-trip (~600ms to
        // GitHub) is the single biggest client cost on the hook path and would push the facts
        // envelope past Claude's 5s SessionStart timeout. PR info is not needed here — the watcher
        // runs its own DetectRepositoryAsync (with PR detection) and backfills it independently.
        if (command == "session-start") {
            // Awaited INSIDE the session-start block after EnsureWatcherRunning so it never delays
            // transcript-capture start.
            deferredRepoTask = RepositoryDetection.EnrichWithRepositoryInfo(router, config, body, clock.Time, budget.Remaining, detectPullRequest: false);
        } else if (command is "session-end" or "subagent-stop") {
            // Budgeted so a slow git probe can't push the bounded POST/spool path past the hook
            // deadline. The await below is also budget-bounded as a hard backstop.
            deferredRepoTask = RepositoryDetection.EnrichWithRepositoryInfo(router, config, body, clock.Time, budget.Remaining, detectPullRequest: false);
        } else {
            body = await RepositoryDetection.EnrichWithRepositoryInfo(router, config, body, clock.Time, detectPullRequest: false);
            HookTiming.Mark("repo-enrich");
        }

        // Resolve the V2 profile once for repo/path exclusion and
        // default_visibility injection. Reading these off the legacy top-level
        // LegacyV1Config silently misses v2 settings (the fields live under
        // the active profile), so per-profile `excluded_repos` / `private`
        // visibility were being ignored.
        var activeProfile = profiles.Effective;

        // Excluded at its start, a session is marked and stays quiet until it ends, wherever its cwd moves; the
        // marker is all the title prompt reads.
        if (await IsSessionExcludedAsync(activeProfile, body, budget)) {
            if (command == "session-start") ExcludeRun(body);
            return 0;
        }
        HookTiming.Mark("scope");

        // Auth lapsed: do not POST and do not drain — every request would 401, so the backlog just
        // waits for the login. Exit cleanly (0) so Claude shows no per-turn error banner; nudge once on
        // session-start via a systemMessage (shown to the user, not injected into the model context).
        if (authStatus is AuthStatus.Expired or AuthStatus.NotAuthenticated or AuthStatus.WrongServer) {
            if (command == "session-start") {
                var notice = new JsonObject {
                    ["systemMessage"] = AuthRejectionNotice.RecordingNotice(
                        AuthRejectionNotice.FromAuthStatus(authStatus))
                };
                WriteSessionStart(writer, notice.ToJsonString(), StartNotice(null));
            }
            return 0;
        }

        // Drain stranded lifecycle events before handling the fresh one. Current session
        // first so a stranded session-start replays before this session's session-end.
        try {
            var drainBudget = TimeSpan.FromMilliseconds(Math.Min(2000, budget.Remaining.TotalMilliseconds));
            var curSid      = JsonNode.Parse(body)?["session_id"]?.GetValue<string>();
            if (drainBudget > TimeSpan.Zero)
                await spool.DrainAllAsync(curSid, ClaudePoster(client, drainBudget), drainBudget, CancellationToken.None);
        } catch { /* fail-open */ }
        HookTiming.Mark("session-spool-drain");

        // default_visibility and plan_content injection for session-start happen INSIDE the
        // session-start block below, after EnsureWatcherRunning and the deferred repo enrichment
        // await, so the watcher (transcript capture) is never delayed by them or by a slow probe.

        // For session-end and subagent-stop: kill watcher BEFORE posting hook
        // so transcript is fully drained before server computes stats.
        switch (command) {
            case "session-end": {
                try {
                    var node           = JsonNode.Parse(body);
                    var sessionId      = node?["session_id"]?.GetValue<string>();
                    var transcriptPath = node?["transcript_path"]?.GetValue<string>();

                    if (sessionId is not null) {
                        // Clamp the pre-drain cap so it cannot consume the entire remaining budget
                        // that the bounded POST needs. Use whichever is smaller.
                        var remaining     = budget.Remaining;
                        var effectiveCap  = TimeSpan.FromMilliseconds(
                            Math.Min(PreHookDrainCap.TotalMilliseconds, remaining.TotalMilliseconds));

                        var unfinished = await TimeBudget.RunCappedOrRemainAsync(
                            async () => {
                                await watchers.KillWatcher(sessionId);

                                if (transcriptPath is not null) {
                                    await watchers.InlineDrainAsync(sessionId, transcriptPath, agentId: null, from: _endingProcess.Value);
                                }
                            },
                            effectiveCap
                        , clock.Time);

                        if (unfinished is not null) {
                            _lateDrain = (sessionId, unfinished);
                            await Console.Error.WriteLineAsync(
                                $"[kcap] session-end pre-drain cap ({effectiveCap.TotalSeconds:0.#}s) elapsed; posting the end, then finishing the transcript"
                            );
                        }
                    }
                } catch (Exception ex) {
                    Console.Error.WriteLine($"[kcap] session-end pre-hook failed: {ex.Message}");
                }
                HookTiming.Mark("watcher-stop-drain");

                body = await AwaitEnrichmentWithinBudget(deferredRepoTask!, body, budget.Remaining, clock.Time);
                HookTiming.Mark("repo-enrich");

                break;
            }
            case "subagent-stop": {
                try {
                    var node           = JsonNode.Parse(body);
                    var sessionId      = node?["session_id"]?.GetValue<string>();
                    var agentId        = node?["agent_id"]?.GetValue<string>();
                    var transcriptPath = node?["transcript_path"]?.GetValue<string>();

                    if (sessionId is not null && agentId is not null) {
                        // Clamp the pre-drain cap so it cannot consume the entire remaining budget
                        // that the bounded POST needs (mirrors the session-end fix). Reserve at
                        // least Safety (1.5s) for the bounded POST so a slow drain doesn't starve
                        // it entirely. Use whichever is smallest.
                        var remaining    = budget.Remaining;
                        var effectiveCap = TimeSpan.FromMilliseconds(
                            Math.Max(0, Math.Min(PreHookDrainCap.TotalMilliseconds,
                                remaining.TotalMilliseconds - HookBudget.Safety.TotalMilliseconds)));

                        var drained = await TimeBudget.RunCappedAsync(
                            async () => {
                                await watchers.KillWatcher($"{sessionId}-{agentId}");

                                if (transcriptPath is not null) {
                                    var agentTranscriptPath = ClaudeSubagentFiles.TranscriptPath(transcriptPath, agentId);
                                    await watchers.InlineDrainAsync(sessionId, agentTranscriptPath, agentId);
                                }
                            },
                            effectiveCap
                        , clock.Time);

                        if (!drained) {
                            await Console.Error.WriteLineAsync(
                                $"[kcap] subagent-stop pre-drain cap ({effectiveCap.TotalSeconds:0.#}s) elapsed; proceeding to POST"
                            );
                        }
                    }
                } catch (Exception ex) {
                    Console.Error.WriteLine($"[kcap] subagent-stop pre-hook failed: {ex.Message}");
                }

                body = await AwaitEnrichmentWithinBudget(deferredRepoTask!, body, budget.Remaining, clock.Time);

                break;
            }
        }

        // Dedicated bounded path for session-start: spawn the watcher FIRST (transcript capture
        // must never be lost even if the POST fails), then a single bounded POST, spool on
        // transient failure, and emit the context envelope + plan-content POST on success.
        if (command == "session-start") {
            var startNode      = JsonNode.Parse(body);
            var sessionId      = startNode?["session_id"]?.GetValue<string>();
            var transcriptPath = startNode?["transcript_path"]?.GetValue<string>();
            var sessionCwd     = startNode?["cwd"]?.GetValue<string>();
            var source         = startNode?["source"]?.GetValue<string>();
            var isResumeOrCompact = source is not null &&
                (source.Equals("resume", StringComparison.OrdinalIgnoreCase) ||
                 source.Equals("compact", StringComparison.OrdinalIgnoreCase));

            // 1. Capture never lost: spawn the watcher before any slow git/gh/POST.
            //    Idempotent — safe to call even if the POST subsequently fails.
            if (sessionId is not null && transcriptPath is not null) {
                try {
                    await watchers.EnsureWatcherRunning(sessionId, transcriptPath,
                        agentId: null, cwd: sessionCwd, skipTitle: isResumeOrCompact, handOffWithin: budget.Remaining);
                } catch (Exception ex) {
                    // The rest still says why to the user, when the disk is what refused it.
                    TryWriteDiagnostic($"could not start recording {sessionId}: {ex.Message}");
                }
            }
            HookTiming.Mark("watcher");

            // Opt-in background skills refresh: detached and never awaited (the hook's latency
            // budget must not pay for a sync); the child throttles itself off the manifest.
            if (activeProfile?.Skills?.AutoSync == true && sessionCwd is not null)
                SkillsAutoSync.SpawnDetached(sessionCwd, starter);

            // Now that the watcher is running, await the deferred repo enrichment (a slow git/gh
            // probe could not have delayed capture start) and then inject default_visibility +
            // plan_content onto the enriched body before the POST.
            body = await deferredRepoTask!;
            HookTiming.Mark("repo-enrich");

            // best-effort git-root discovery for the session's cwd, fed to the server's
            // plan-artifact discovery so a repo-file plan/spec found at the workspace root can be
            // attributed even when cwd is a subdirectory. Fail-open: GitRepository.FindRoot swallows
            // I/O errors and returns null when no repo is found, in which case the field is simply
            // omitted (older servers ignore unknown fields regardless).
            var repoRoot = sessionCwd is null ? null : GitRepository.FindRoot(sessionCwd);

            if (repoRoot is not null) {
                try {
                    var node = JsonNode.Parse(body);

                    if (node is not null) {
                        node["workspace_root"] = repoRoot;
                        body                    = node.ToJsonString();
                    }
                } catch {
                    // Best effort
                }
            }

            // A degradation must reach the user, so it rides whatever this arm writes to stdout below.
            var startNotice = StartNotice(sessionId is null ? null : FreezePolicySnapshot(sessionId, repoRoot));
            HookTiming.Mark("policy-snapshot");

            // Inject default_visibility from the active V2 profile. The legacy top-level
            // LegacyV1Config.DefaultVisibility shape is not populated by v2 configs (the field
            // lives under the profile), so reading it there silently fell back to "org_public"
            // and ignored per-profile `private` settings.
            if (activeProfile?.DefaultVisibility is { } vis) {
                try {
                    var node = JsonNode.Parse(body);

                    if (node is not null) {
                        node["default_visibility"] = vis;
                        body                       = node.ToJsonString();
                    }
                } catch {
                    // Best effort
                }
            }

            // Read plan file if slug is known and inject plan_content into payload.
            var planContentInjected = false;

            try {
                var node = JsonNode.Parse(body);
                var slug = node?["slug"]?.GetValue<string>();

                if (slug is not null) {
                    var planContent = ReadPlanFile(slug, ClaudeLayoutFor(transcriptPath));

                    if (planContent is not null) {
                        node!["plan_content"] = planContent;
                        body                  = node.ToJsonString();
                        planContentInjected   = true;
                    }
                }
            } catch {
                // Best effort
            }

            // Ordering guard: if this session's backlog couldn't fully drain, spool the fresh
            // session-start so a stranded session-start always reaches the server first.
            if (CurrentSessionHasBacklog(spool, sessionId)) {
                if (sessionId is not null) {
                    spool.Append(sessionId, "session-start", body);
                    await Console.Error.WriteLineAsync($"[kcap] session-start spooled (ordering guard); will retry on the next kcap hook ({sessionId})");
                }
                WriteSessionStart(writer, null, startNotice);
                return 0;
            }

            // The capabilities go on postBody only, never on the spooled `body`: a replay renders
            // nothing and arms no prompt, so a spooled capability would let the server mark notices
            // delivered, run the feed, or route passes for output no agent ever sees. Each opt-out is
            // read from the effective profile, which also covers KCAP_URL users. The feed's guidance
            // names kcap-workitems tools, so without them it is neither requested nor rendered.
            var audience                    = Audience;
            var coordinationNoticesDisabled = activeProfile?.DisableCoordinationNotices is true;
            var nextWorkDisabled            = activeProfile?.DisableNextWorkNudge is true || !audience.GetsNextWork
                                           || !WorkItemsNudgeEmitter.ToolsRegisteredFor(HarnessId.Claude, harnesses, audience: audience);
            JsonNode? capabilityNode = null;
            try {
                capabilityNode = JsonNode.Parse(body);
                if (capabilityNode is not null) {
                    if (passNoticesCapable)
                        capabilityNode["pass_notices"] = AotJsonString(ClaudePassNotices.CapabilityVersion);
                    if (!coordinationNoticesDisabled)
                        capabilityNode["coordination_notices"] = AotJsonString(CoordinationNoticesEmitter.CapabilityVersion);
                }
            } catch {
                // Best effort — never fail the hook building the capability field.
                capabilityNode = null;
            }

            // kick off the team-memory index fetch in PARALLEL with the hook POST so
            // it adds no latency to the critical path. Fully best-effort / fail-open: any failure,
            // a 401, or a budget overrun yields a null fragment and nothing is injected. Started
            // after the ordering-guard / backlog returns above so a spooled session-start doesn't
            // pay for a fetch it won't use.
            var memoryDisabled = profiles.Resolution.Profile?.DisableMemoryIndex is true || !audience.GetsDriverGuidance;
            var lifecycleReason = source?.ToLowerInvariant() switch {
                "resume" => SessionLifecycleReason.Resume,
                "reopen" => SessionLifecycleReason.Reopen,
                "fork" => SessionLifecycleReason.Fork,
                "compact" => SessionLifecycleReason.Compact,
                _ => SessionLifecycleReason.New
            };
            var flowsDisabled = SessionStartMemoryHookSupport.FlowsLaneDisabled(HarnessId.Claude, harnesses, audience: audience);
            var memoryIndexTask = StartMemoryIndexTask(nativeSessionId, sessionCwd, memoryDisabled, flowsDisabled, lifecycleReason, budget.Remaining, lateDiagnostic);

            // 2. Single bounded POST — keep resp alive to read the response body for the
            //    context-envelope emission and plan-content POST on success.
            var remaining = budget.Remaining;

            // The feed budget comes from the same snapshot the POST is bounded by, so it can never
            // promise the server more time than the POST will wait.
            var postBody         = body;
            var nextWorkWithheld = false;
            if (capabilityNode is not null) {
                try {
                    if (!nextWorkDisabled && NextWorkEmitter.FeedBudgetMs(remaining) is { } feedBudgetMs) {
                        capabilityNode["next_work"]           = AotJsonString(NextWorkEmitter.CapabilityVersion);
                        capabilityNode["next_work_budget_ms"] = feedBudgetMs;
                    } else {
                        nextWorkWithheld = !nextWorkDisabled;
                    }
                    postBody = capabilityNode.ToJsonString();
                } catch {
                    // Best effort — never fail the hook building the capability field.
                }
            }

            var startSnapshot = sessionId is null ? null : spool.RunStartSnapshot(sessionId);

            HttpResponseMessage? resp = null;
            try {
                if (remaining > TimeSpan.Zero) {
                    // postBody carries the live-only capabilities; the spool below uses the
                    // capability-free `body` so a replay never claims what it cannot render.
                    using var content = new StringContent(postBody, Encoding.UTF8, "application/json");
                    resp = await client.PostOnceAsync($"{Url}/hooks/session-start", content, clock.Time, remaining, CancellationToken.None);
                }
            } catch { resp = null; }
            HookTiming.Mark("post");

            // Written after the POST, so a stalled stderr can neither spend the POST's time nor cost the body its capabilities.
            if (nextWorkWithheld)
                TryWriteDiagnostic($"session-start next-work list not requested: {remaining.TotalMilliseconds:F0}ms left of the hook budget");

            if (resp is null || !resp.IsSuccessStatusCode) {
                var code      = resp is null ? 0 : (int)resp.StatusCode;
                var retryable = resp is null || HookSpool.IsRetryable(code);
                resp?.Dispose();
                if (retryable && sessionId is not null) {
                    await ReportSpoolAsync(spool.Append(sessionId, "session-start", body),
                                           "session-start", sessionId, FailureReason(code), unusableUrl: false);
                }

                // The envelope below is built only from a 2xx body, so this is the arm's only
                // stdout write — without it the start event is dropped in silence.
                var rejection = code == 401
                    ? new JsonObject { ["systemMessage"] = AuthRejectionNotice.RecordingNotice(StoredCredentialState.LooksValid) }.ToJsonString()
                    : null;
                WriteSessionStart(writer, rejection, startNotice);

                return 0;
            }

            if (sessionId is not null) spool.NoteRunStarted(sessionId, startSnapshot);

            // resp is 2xx — read the body ONCE for the envelope + plan-content emission.
            JsonNode? responseNode = null;
            try {
                var responseBody = await resp.Content.ReadAsStringAsync();
                responseNode = JsonNode.Parse(responseBody);
            } catch {
                // Best effort — envelope is optional; don't fail the hook.
            }

            if (sessionId is not null && ClaudePassNotices.AckDelivers(responseNode)) new PassNoticeSessions(config).Arm(sessionId, Url);

            // Plan-content POST from response-resolved slug (only if not already injected).
            if (responseNode is not null && !planContentInjected && sessionId is not null) {
                try {
                    var resolvedSlug = responseNode["slug"]?.GetValue<string>();

                    if (resolvedSlug is not null) {
                        var planContent = ReadPlanFile(resolvedSlug, ClaudeLayoutFor(transcriptPath));

                        if (planContent is not null && budget.Remaining > TimeSpan.Zero) {
                            await PostPlanContentAsync(client, clock.Time, Url, sessionId, planContent, budget.Remaining);
                        }
                    }
                } catch {
                    // Best effort
                }
            }

            // Context-envelope emission (lessons/version-nudge).
            string? envelope = null;

            if (responseNode is not null) {
                try {
                    // The effective profile, not profiles.Resolution.Profile: the latter is null
                    // whenever --server-url or KCAP_URL wins, which would ignore the opt-out.
                    var disabled        = activeProfile?.DisableSessionGuidelines is true;
                    var lessonsFragment = SessionGuidelinesEmitter.BuildFragment(responseNode, disabled);
                    audience = audience.WithAck(responseNode);
                    var nextWorkFragment = NextWorkEmitter.BuildFragmentOrInstruction(responseNode, nextWorkDisabled || !audience.GetsNextWork, Url);
                    // update_check=false opts out of ALL kcap update nudging, including the
                    // in-agent one — skip emission entirely rather than let a server that still
                    // sends `version` sneak the fragment past a locally-disabled preference.
                    var updateCheckOff  = profiles.Resolution.Profile?.UpdateCheck is false;
                    var nudgeFragment   = updateCheckOff || !audience.GetsOnboarding
                        ? null
                        : VersionNudgeEmitter.BuildFragment(responseNode, CapacitorVersion.CurrentDisplay());
                    // join the parallel memory-index fetch, bounded by the remaining
                    // hook budget so a slow fetch can't delay the hook (fail-open → null).
                    var memoryFragment = await AwaitMemoryFragmentAsync(memoryIndexTask, budget);
                    HookTiming.Mark("memory-and-flows");
                    if (!audience.GetsDriverGuidance) memoryFragment = null;

                    // Coordination notices ride the hook POST response (no extra fetch), same as the
                    // guidelines fragment. Gated on the same opt-out that suppressed the capability
                    // above: when disabled the server was never asked and returns nothing, but the
                    // gate is defense-in-depth so the opt-out holds even against an over-eager server.
                    var coordinationFragment = CoordinationNoticesEmitter.BuildFragment(
                        responseNode, coordinationNoticesDisabled);

                    // The static nudges, each gated on its server being loaded by this session.
                    var sessionNudges = SessionNudges.Resolve(HarnessId.Claude, sessionId, activeProfile, harnesses, PlanEntitlementStore.Get(Url, config, clock.Time.GetUtcNow()), audience, sessionCwd, home);
                    // Opted out for a hosted session, which leaves the first-run notice armed for a person's next one.
                    var harnessNudge = HarnessNudgeEmitter.ResolveFragmentForHook(activeProfile?.DisableHarnessNudge is true || !audience.GetsOnboarding, config, harnesses, clock.Time);
                    var firstRunNotice = FirstRunNoticeEmitter.Resolve(activeProfile?.DisableFirstRunNotice is true || !audience.GetsOnboarding, config, HarnessId.Claude, harnesses);

                    // Short instructions are funded first so the server-sized lists absorb the cap.
                    envelope = SessionStartAdditionalContext.BuildRankedEnvelope([
                        new(lessonsFragment, Rank: 2, Trimmable: true, Name: "guidelines"),
                        new(nextWorkFragment, Rank: 1, Name: "next work"),
                        new(nudgeFragment, Name: "version nudge"),
                        new(coordinationFragment, Rank: 2, Trimmable: true, Name: "coordination notices"),
                        new(sessionNudges, Name: "session nudges"),
                        new(harnessNudge, Name: "harness nudge"),
                        new(firstRunNotice, Name: "first-run notice"),
                        new(memoryFragment, Rank: 3, Trimmable: true, Name: "memory and flows"),
                    ], TryWriteDiagnostic);
                } catch {
                    // Best effort — never break session capture for hook output emission.
                }
            }

            resp.Dispose();

            WriteSessionStart(writer, envelope, startNotice);
            HookTiming.Mark("context");

            return 0;
        }

        // Dedicated bounded POST for session-end: single attempt clamped to the remaining
        // hook budget, spools on transient failure, and checks generate_whats_done on success.
        // Other commands continue through the shared bounded path below.
        if (command == "session-end") {
            // Parse once: stamp ended_at and extract sessionId in a single pass.
            string? sessionId = null;
            try {
                var node = JsonNode.Parse(body);
                sessionId = node?["session_id"]?.GetValue<string>();
                if (node is not null) {
                    // Stamped before the body is frozen so a spooled replay carries the count too.
                    if (sessionId is not null) StampPassThroughCount(node, sessionId);
                    node["ended_at"] = clock.Time.GetUtcNow().ToString("O");
                    body             = node.ToJsonString();
                }
            } catch { /* ignored */ }

            // The session is over and the server holds the uploaded snapshot, so nothing here is
            // read again — and session-end is the only thing that evicts these directories.
            if (sessionId is not null) {
                EvictPolicyState(sessionId);
                new PlanReadNudgeLedger(config).Evict(sessionId.Replace("-", ""));
                new TaskListNudgeLedger(config).Evict(sessionId.Replace("-", ""));
            }

            if (sessionId is not null && watchers.ClaimSessionEnd(sessionId, _endingProcess.Value) is var turn and not SessionEndTurn.Yours) {
                await Console.Error.WriteLineAsync(SessionEndLeftAlone(sessionId, turn, "not posted"));
                _endSettled = true;
                return 0;
            }

            // Ordering guard: if this session's backlog couldn't fully drain, spool the fresh
            // session-end so a stranded session-start always reaches the server before it.
            if (CurrentSessionHasBacklog(spool, sessionId)) {
                if (sessionId is not null) {
                    _endSettled = spool.Append(sessionId, "session-end", body);
                    if (_endSettled) watchers.SessionEndPosted(sessionId, _endingProcess.Value);
                    await Console.Error.WriteLineAsync($"[kcap] session-end spooled (ordering guard); will retry on the next kcap hook ({sessionId})");
                }
                return 0;
            }

            var remaining  = budget.Remaining;
            HttpResponseMessage? resp = null;
            try {
                if (remaining > TimeSpan.Zero) {
                    using var content = new StringContent(body, Encoding.UTF8, "application/json");
                    resp = await client.PostOnceAsync($"{Url}/hooks/session-end", content, clock.Time, remaining, CancellationToken.None);
                }
            } catch { resp = null; }
            HookTiming.Mark("post");

            if (resp is null || !resp.IsSuccessStatusCode) {
                var code      = resp is null ? 0 : (int)resp.StatusCode;
                var retryable = resp is null || HookSpool.IsRetryable(code);
                resp?.Dispose();
                if (retryable) {
                    if (sessionId is not null) {
                        _endSettled = spool.Append(sessionId, "session-end", body);
                        if (_endSettled) watchers.SessionEndPosted(sessionId, _endingProcess.Value);

                        await ReportSpoolAsync(_endSettled, "session-end", sessionId, FailureReason(code), unusableUrl: false);
                    } else {
                        await Console.Error.WriteLineAsync("[kcap] session-end transient failure but session_id missing — cannot spool; event dropped");
                    }
                } else {
                    // Refused for good, as a deleted session's end is: nothing is left to deliver first, or after.
                    if (sessionId is not null) watchers.SessionEndRefused(sessionId, _endingProcess.Value);
                    _endSettled = true;
                }
                return 0;
            }

            if (sessionId is not null) watchers.SessionEndPosted(sessionId, _endingProcess.Value);
            _endSettled = true;

            try {
                var node = JsonNode.Parse(await resp.Content.ReadAsStringAsync());
                if (node?["generate_whats_done"]?.GetValue<bool>() == true && sessionId is not null)
                    watchers.SpawnWhatsDoneGenerator(sessionId);
            } catch { /* ignored */ }
            resp.Dispose();
            return 0;
        }

        // Dedicated bounded POST for the per-agent subagent-stop: a single attempt clamped to the
        // remaining hook budget that spools on transient failure, so a dropped SubagentCompleted is
        // replayed on the next hook. Only the stop carrying agent_id maps to a completion;
        // without it, fall through to the shared best-effort path (behavior unchanged).
        if (command == "subagent-stop") {
            string? sessionId = null, agentId = null;
            try {
                var node  = JsonNode.Parse(body);
                sessionId = node?["session_id"]?.GetValue<string>();
                agentId   = node?["agent_id"]?.GetValue<string>();
            } catch { /* ignored */ }

            if (sessionId is not null && agentId is not null) {
                // Ordering guard: if this session's backlog couldn't fully drain, spool the fresh
                // subagent-stop so a stranded session-start reaches the server before it.
                if (CurrentSessionHasBacklog(spool, sessionId)) {
                    spool.Append(sessionId, "subagent-stop", body);
                    await Console.Error.WriteLineAsync($"[kcap] subagent-stop spooled (ordering guard); will retry on the next kcap hook ({sessionId}/{agentId})");
                    return 0;
                }
                var remaining = budget.Remaining;
                HttpResponseMessage? resp = null;
                try {
                    if (remaining > TimeSpan.Zero) {
                        using var content = new StringContent(body, Encoding.UTF8, "application/json");
                        resp = await client.PostOnceAsync($"{Url}/hooks/subagent-stop", content, clock.Time, remaining, CancellationToken.None);
                    }
                } catch { resp = null; }

                if (resp is null || !resp.IsSuccessStatusCode) {
                    var code      = resp is null ? 0 : (int)resp.StatusCode;
                    var retryable = resp is null || HookSpool.IsRetryable(code);
                    resp?.Dispose();
                    if (retryable) {
                        await ReportSpoolAsync(spool.Append(sessionId, "subagent-stop", body),
                                               "subagent-stop", $"{sessionId}/{agentId}", FailureReason(code), unusableUrl: false);
                    }
                    return 0;
                }

                resp.Dispose();
                return 0;
            }
        }

        if (command == "stop") ClearTurnJournal(body);

        // One attempt inside what is left of the event's ceiling: the host kills the hook at its manifest
        // timeout, so a retry that outlives it loses the event and holds the agent's turn for nothing.
        var genericSessionId = SessionIdOf(body);
        var spools           = command != "notification" && genericSessionId is not null;

        // Not posted live: spooled behind a backlog or after a failure. The local work below still runs, a
        // subagent's recorder above all, since a replay posts the event and nothing else.
        var deferred = false;

        // Deferred even when the append fails: posting live ahead of the backlog breaks its order.
        if (spools && CurrentSessionHasBacklog(spool, genericSessionId)) {
            await ReportSpoolAsync(spool.Append(genericSessionId!, command, body), command, genericSessionId!, "ordering guard", unusableUrl: false);
            deferred = true;
        }

        HttpResponseMessage? response = null;
        try {
            if (!deferred && budget.Remaining > TimeSpan.Zero) {
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                response = await client.PostOnceAsync($"{Url}/hooks/{command}", content, clock.Time, budget.Remaining, CancellationToken.None);
            }
        } catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) {
            response = null;
        }
        HookTiming.Mark("post");

        if (!deferred && (response is null || !response.IsSuccessStatusCode)) {
            var code      = response is null ? 0 : (int)response.StatusCode;
            var retryable = response is null || HookSpool.IsRetryable(code);
            response?.Dispose();
            response = null;

            if (!retryable) {
                Console.Error.WriteLine($"HTTP {code}");

                return 1;
            }

            if (spools) {
                await ReportSpoolAsync(spool.Append(genericSessionId!, command, body), command, genericSessionId!, FailureReason(code), unusableUrl: false);
            } else {
                await Console.Error.WriteLineAsync($"[kcap] {command} dropped ({FailureReason(code)})");
            }

            // Exit 0 is deliberate: any non-zero exit renders as Claude's opaque hook-error banner
            // instead of the notice. `stop` only — `notification` fires per permission prompt and
            // would stack duplicates within one turn.
            if (code == 401 && command == "stop") {
                writer.WriteLine(new JsonObject { ["systemMessage"] = AuthRejectionNotice.RecordingNotice(StoredCredentialState.LooksValid) }.ToJsonString());
            }

            deferred = true;
        }

        if (command == "stop" && response is not null) {
            string? ack = null;
            try { ack = await response.Content.ReadAsStringAsync(); } catch { /* ignored */ }

            // The block's reason names kcap-workitems tools, so without them it is never sent.
            var audience         = Audience;
            var nextWorkDisabled = activeProfile?.DisableNextWorkNudge is true
                                || !WorkItemsNudgeEmitter.ToolsRegisteredFor(HarnessId.Claude, harnesses, audience: audience);
            JsonNode? payload = null;
            try { payload = JsonNode.Parse(body); } catch { /* ignored */ }

            if (ClaudeCompletionNudge.ShouldBlock(ack, nextWorkDisabled, payload, audience))
                writer.WriteLine(ClaudeCompletionNudge.BlockDecision);
        }

        response?.Dispose();

        switch (command) {
            case "subagent-start": {
                var node           = JsonNode.Parse(body);
                var sessionId      = node?["session_id"]?.GetValue<string>();
                var agentId        = node?["agent_id"]?.GetValue<string>();
                var transcriptPath = node?["transcript_path"]?.GetValue<string>();

                if (sessionId is not null && agentId is not null && transcriptPath is not null) {
                    var agentTranscriptPath = ClaudeSubagentFiles.TranscriptPath(transcriptPath, agentId);
                    await watchers.EnsureWatcherRunning($"{sessionId}-{agentId}", agentTranscriptPath, agentId, sessionId, handOffWithin: budget.Remaining);
                }

                break;
            }
            case "notification" or "stop": {
                var node           = JsonNode.Parse(body);
                var sessionId      = node?["session_id"]?.GetValue<string>();
                var transcriptPath = node?["transcript_path"]?.GetValue<string>();
                var sessionCwd     = node?["cwd"]?.GetValue<string>();

                if (sessionId is not null && transcriptPath is not null) {
                    await watchers.EnsureWatcherRunning(sessionId, transcriptPath, agentId: null, cwd: sessionCwd, handOffWithin: budget.Remaining);
                }
                HookTiming.Mark("watcher");

                break;
            }
        }

        return 0;
    }

    /// <summary>
    /// Freezes the session's approval policy at session start rather than at the first tool call, so
    /// an edit landing mid-session cannot change what governs a session already under way. Returns
    /// the degradation notice the user must see, or null when there is nothing to say.
    /// </summary>
    string? FreezePolicySnapshot(string sessionId, string? repoRoot) {
        try {
            var snapshot = new PolicySnapshotStore(config).LoadOrBuild(sessionId, repoRoot);

            return snapshot is { Degraded: true, Degradations.Count: > 0 }
                ? $"[kcap] approval policy degraded: {snapshot.Degradations[0]}"
                : null;
        } catch {
            // Best effort — a policy hiccup never fails the hook.
            return null;
        }
    }

    /// <summary>What the user must be told at session start: a degraded policy, and data that can't be saved.</summary>
    string? StartNotice(string? policyNotice) {
        var storage = StorageCheck.Run(StorageCheck.Folders(config)) is { } problem ? $"[kcap] {problem.Describe()}" : null;

        return (policyNotice, storage) switch {
            (null, _) => storage,
            (_, null) => policyNotice,
            _         => $"{policyNotice}\n{storage}",
        };
    }

    /// <summary>A diagnostic that fails to write is dropped: it must never cost the session its context.</summary>
    static void TryWriteDiagnostic(string message) {
        try { Console.Error.WriteLine($"[kcap] {message}"); } catch { /* stderr unavailable */ }
    }

    /// <summary>
    /// Writes the session-start arm's single stdout object, folding the notices for the user
    /// into whatever the flow produced. One object, never two: Claude parses the hook's stdout as
    /// one value, so a notice written beside an envelope would cost the reader both.
    /// </summary>
    static void WriteSessionStart(TextWriter writer, string? json, string? userNotice) {
        if (userNotice is null) {
            if (json is not null) writer.WriteLine(json);

            return;
        }

        JsonObject? merged;
        try { merged = json is null ? new JsonObject() : JsonNode.Parse(json) as JsonObject; }
        catch { merged = null; }

        if (merged is null) {
            writer.WriteLine(json);

            return;
        }

        merged["systemMessage"] = merged["systemMessage"] is JsonValue existing && existing.TryGetValue<string>(out var text)
            ? $"{text}\n{userNotice}"
            : userNotice;

        writer.WriteLine(merged.ToJsonString());
    }

    static TimeSpan JudgeShare(HookBudget budget) =>
        budget.Remaining < ClaudePolicySeam.JudgeBudget ? budget.Remaining : ClaudePolicySeam.JudgeBudget;

    /// <summary>Records how many tool calls ran past the policy engine unmatched, and resets the
    /// counter so a resumed session never re-reports them.</summary>
    void StampPassThroughCount(JsonNode node, string sessionId) {
        try {
            var count = new PolicyDecisionJournal(config).TakePassThroughCount(sessionId);
            if (count > 0) node["policy_pass_through_count"] = count;
        } catch { /* ignored */ }
    }

    /// <summary>Drops the session's snapshot, journal, judge scan state and snapshot-upload markers. Best effort
    /// throughout: a file that will not delete costs disk, never the hook.</summary>
    void EvictPolicyState(string sessionId) {
        var key = PolicySnapshotStore.Sanitize(sessionId);
        TryDelete(config.Path("policy", "sessions", $"{key}.json"));
        TryDelete(config.Path("policy", "journal", $"{key}.json"));
        TryDelete(ClaudeJudgeDeclarationReader.StatePath(config, sessionId));

        try {
            var uploaded = config.Path("policy", "uploaded");

            if (Directory.Exists(uploaded)) {
                // The same sanitized key the emitter names the marker with — the raw id can carry a
                // separator that would put the file somewhere this prefix never sees. Matched by
                // prefix rather than a glob because the key is followed by a snapshot-id suffix.
                foreach (var marker in Directory.EnumerateFiles(uploaded)) {
                    if (Path.GetFileName(marker).StartsWith($"{key}-", StringComparison.Ordinal)) TryDelete(marker);
                }
            }
        } catch { /* ignored */ }

        static void TryDelete(string path) {
            try { File.Delete(path); } catch { /* ignored */ }
        }
    }

    /// <summary>
    /// Extracts <c>hook_event_name</c> from a hook payload. Returns null if
    /// the payload is malformed or the field is missing. Best-effort —
    /// errors are swallowed so a malformed payload doesn't crash the CLI.
    /// </summary>
    static string? ExtractEventName(string body) {
        try {
            return JsonNode.Parse(body)?["hook_event_name"]?.GetValue<string>();
        } catch {
            return null;
        }
    }

    /// <summary>
    /// Normalizes a hook event name to kebab-case: <c>SessionStart</c>,
    /// <c>session_start</c>, and <c>session-start</c> all return
    /// <c>session-start</c>.
    /// </summary>
    internal static string ToKebab(string s) {
        if (string.IsNullOrEmpty(s)) return s;

        var sb = new StringBuilder(s.Length + 4);

        for (var i = 0; i < s.Length; i++) {
            var c = s[i];

            if (c == '_') {
                sb.Append('-');
            } else if (char.IsUpper(c)) {
                if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
                sb.Append(char.ToLowerInvariant(c));
            } else {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    static void NormalizeGuidField(JsonNode node, string fieldName) {
        var value = node[fieldName]?.GetValue<string>();

        if (value is not null && value.Contains('-')) {
            node[fieldName] = value.Replace("-", "");
        }
    }

    async Task<string?> StartMemoryIndexTask(
        string? nativeSessionId,
        string? cwd,
        bool disabled,
        bool flowsDisabled,
        SessionLifecycleReason reason,
        TimeSpan budget,
        Action<string> diagnostic) {
        if ((disabled && flowsDisabled) || string.IsNullOrEmpty(nativeSessionId) || budget <= TimeSpan.Zero)
            return null;

        // The memory subsystem is optional, and the whole fetch stays inside the fail-open boundary.
        try {
            var store    = SessionStartMemoryLeaseStore.Create(config, clock.Time);
            var provider = SessionStartMemoryHookSupport.CompositeProvider(router, config, workdir, http.ForMemoryAsync, clock.Time, diagnostic: diagnostic);

            // Claude's guidelines arrive with the SessionStart response, so the composite runs memory and flows only.
            return await new SessionStartMemoryOrchestrator(store, provider, clock.Time, diagnostic).GetFragmentAsync(
                new SessionMemoryLifecycle(HarnessId.Claude, nativeSessionId, null,
                    IsTopLevel: true, ClassificationAuthoritative: true, reason,
                    CallbackMayRepeat: false),
                new SessionStartMemoryContextRequest(Url, cwd, disabled, budget, CancellationToken.None,
                    GuidelinesDisabled: true, WakeUpsWanted: Audience.GetsWakeUps, FlowsDisabled: flowsDisabled));
        } catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException) {
            return null;
        }
    }

    static async Task<string?> AwaitMemoryFragmentAsync(Task<string?> task, HookBudget budget) {
        try {
            var remaining = budget.Remaining;
            if (remaining > TimeSpan.Zero) return await task.WaitAsync(remaining, budget.Time);
            if (task.IsCompletedSuccessfully) return task.Result;
        } catch (TimeoutException) {
        } catch {
            return null;
        }

        await Console.Error.WriteLineAsync("[kcap] session-start memory and flows context dropped: no response within the hook budget");
        return null;
    }

    ClaudePaths ClaudeLayoutFor(string? transcriptPath) =>
        AccountPaths.ClaudeLayoutFor(transcriptPath, accounts, home, harnesses.Of<ClaudeHarness>().Paths);

    static string? ReadPlanFile(string slug, ClaudePaths paths) {
        var planPath = Path.Combine(paths.Plans, $"{slug}.md");

        try {
            return File.Exists(planPath) ? File.ReadAllText(planPath) : null;
        } catch (Exception ex) {
            Console.Error.WriteLine($"[kcap] Failed to read plan file at {planPath}: {ex.Message}");

            return null;
        }
    }

    static async Task PostPlanContentAsync(HttpClient httpClient, TimeProvider time, string url, string sessionId, string planContent, TimeSpan within) {
        var       obj         = new JsonObject { ["plan_content"] = planContent };
        using var planPayload = new StringContent(obj.ToJsonString(), Encoding.UTF8, "application/json");
        using var _           = await httpClient.PostOnceAsync($"{url}/api/sessions/{sessionId}/plan", planPayload, time, within, CancellationToken.None);
    }

    /// <summary>
    /// Returns a poster closure that POSTs a spooled entry to the server and maps the response
    /// to a <see cref="DrainOutcome"/>. On a successful <c>session-end</c> replay, handles the
    /// <c>generate_whats_done</c> side effect so it is not lost.
    /// </summary>
    internal Func<string, string, Task<DrainOutcome>> ClaudePoster(HttpClient client, TimeSpan perAttempt) =>
        async (route, body) => {
            try {
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                using var resp    = await client.PostOnceAsync($"{Url}/hooks/{route}", content, clock.Time, perAttempt, CancellationToken.None);
                if (!resp.IsSuccessStatusCode) return HookSpool.OutcomeOf((int)resp.StatusCode);
                if (route == "session-end") {
                    try {
                        var node = JsonNode.Parse(await resp.Content.ReadAsStringAsync());
                        var sid  = JsonNode.Parse(body)?["session_id"]?.GetValue<string>();
                        if (node?["generate_whats_done"]?.GetValue<bool>() == true && sid is not null)
                            watchers.SpawnWhatsDoneGenerator(sid);
                    } catch { /* ignored */ }
                }
                return DrainOutcome.Delivered;
            } catch (Exception ex) when (!UnansweredPosts.Sent(ex)) {
                // One that may have reached the server goes through, for the drain to record.
                return DrainOutcome.TransientStop;
            }
        };

    static string? SessionIdOf(string body) {
        try { return JsonNode.Parse(body)?["session_id"]?.GetValue<string>(); } catch { return null; }
    }

    // The turn is over, so its pending asks expire with it: a decision journalled for one turn
    // must never answer an identical call in the next.
    void ClearTurnJournal(string body) {
        try {
            if (SessionIdOf(body) is { } sid) new PolicyDecisionJournal(config).ClearTurn(sid);
        } catch { /* ignored */ }
    }

    /// <summary>
    /// Returns true if the given session still has undelivered spool entries. Used as an ordering
    /// guard so a stranded session-start always reaches the server before its session-end.
    ///
    /// <para>Delegates to the public <see cref="HookSpool.HasBacklog"/> rather than
    /// re-implementing the file checks: the ordered drain (now running on every non-Codex hook,
    /// including <c>--claude</c>) can WITHHOLD a spooled session-end in the <c>.ordered-*</c> temp
    /// namespace pending the transcript tail. A stale private check that only looked at
    /// <c>{sid}.jsonl</c> / <c>{sid}.*.draining</c> would miss that withheld terminal and let a later
    /// Claude hook (e.g. subagent-stop) post directly, AHEAD of the still-withheld session-end —
    /// the exact cross-spool ordering violation Blockers 1/3 exist to prevent. <c>HasBacklog</c>
    /// covers all three namespaces; <see cref="CursorHookCommand"/> already routes through it.</para>
    /// </summary>
    static bool CurrentSessionHasBacklog(HookSpool spool, string? sid) =>
        sid is not null && spool.HasBacklog(sid);

    // Under NativeAOT a string assigned into a JsonObject throws for want of type metadata (only
    // bool/int/double have a reflection-free path), and the capability block's catch would then
    // silently drop every capability; a parsed JSON string node avoids the metadata lookup.
    static JsonNode AotJsonString(string value) => JsonNode.Parse($"\"{JsonEncodedText.Encode(value)}\"")!;
}
