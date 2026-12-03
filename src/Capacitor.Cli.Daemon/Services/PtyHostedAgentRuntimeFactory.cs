using System.Collections.Frozen;
using Capacitor.Cli.Core.Commands;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Daemon.Harness.Codex;
using Capacitor.Cli.Daemon.Pty;
using Capacitor.Models.Transcripts.UserMessages;
using Microsoft.Extensions.Logging;
using Capacitor.Cli.Core;

namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// <see cref="IHostedAgentRuntimeFactory"/> for the interactive PTY-backed CLIs (Claude, Codex):
/// builds the <see cref="LauncherContext"/>, runs <see cref="IHostedAgentLauncher.Prepare"/> then
/// <see cref="IHostedAgentLauncher.BuildArgs"/>, assembles the daemon-injected env vars, spawns the
/// PTY and wraps it in a <see cref="PtyHostedAgentRuntime"/>. A prompt that would otherwise sit on
/// the command line is withheld from the args and pasted through the runtime after spawn.
///
/// <see cref="CodexHooksNotInstalledException"/> from <c>Prepare</c> propagates to the orchestrator,
/// which maps it to <c>LaunchFailed</c> and worktree cleanup. Any other <c>Prepare</c> failure is
/// logged and swallowed so a settings-overlay glitch never blocks a launch.
/// </summary>
/// <param name="home">The daemon's home, against which an account directory is told apart from the
/// vendor's built-in one.</param>
internal sealed partial class PtyHostedAgentRuntimeFactory(
        IHostedAgentLauncher                  launcher,
        IPtyProcessFactory                    ptyFactory,
        ILogger<PtyHostedAgentRuntimeFactory> logger,
        TimeProvider                          time,
        UserHome                              home
    ) : IHostedAgentRuntimeFactory {
    public string Vendor            => launcher.Vendor;
    public bool   SupportsUnattended => launcher.SupportsUnattended;
    public bool   SupportsPrReview   => launcher.SupportsPrReview;
    public bool   SupportsBorrowedReviewFlow => launcher.SupportsBorrowedReviewFlow;
    public bool   SupportsRestartResume(string? runtimeTransport) => launcher.SupportsResume;
    public bool   SupportsReviewerRestartResume(string? runtimeTransport, Core.LocalIpc.WorkLocation work) =>
        work == Core.LocalIpc.WorkLocation.OwnedWorktree && launcher.SupportsReviewerResume;

    /// <summary>The launcher passes no prompt argument for an empty prompt and nothing is pasted, so the agent
    /// reopens its session and waits.</summary>
    public bool ResumesIdleWithoutPrompt(string? runtimeTransport) => SupportsRestartResume(runtimeTransport);

    public bool ReportsLostWork(string? transcriptPath) => launcher.ReportsLostWork(transcriptPath);

    public string? BorrowedReviewContainment => launcher.BorrowedReviewContainment;

    /// <summary>PTY factories delegate reviewer-model resolution to their launcher-owned policy — the
    /// launcher (Claude, Codex) owns its accepted aliases/ids and canonical/equivalence behavior.</summary>
    public IReviewerModelResolver? ReviewerModelResolver => launcher.ReviewerModelResolver;

    public string CliPath => launcher.CliPath;

    public bool IsAvailable() => launcher.IsAvailable();

    public IReadOnlyList<string> ContextCapabilities(string? cliVersion) => launcher.ContextCapabilities(cliVersion);

    public AgentPostureEnforcement PostureEnforcement => launcher.PostureEnforcement;

    /// <remarks>
    /// <paramref name="ct"/> is accepted for interface parity with <see cref="IHostedAgentRuntimeFactory"/>
    /// but is not observed on this path — <c>Prepare</c>, <c>BuildArgs</c>, and the PTY spawn are all
    /// synchronous/uncancellable, matching the pre-refactor behavior this factory was extracted from
    /// (not a regression introduced here). A caller should not assume cancelling <paramref name="ct"/>
    /// aborts an in-flight PTY launch.
    /// </remarks>
    public async Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) {
        var launcherCtx = new LauncherContext(
            AgentId: ctx.AgentId,
            SourceRepoPath: ctx.SourceRepoPath,
            Worktree: ctx.Worktree,
            Prompt: ctx.Prompt,
            Model: ctx.Model,
            Effort: ctx.Effort,
            Tools: ctx.Tools,
            IsReview: ctx.IsReview,
            IsReviewFlow: ctx.IsReviewFlow,
            Review: ctx.Review,
            // The review-launch MCP server command must be the kcap binary (ctx.CapacitorPath),
            // NOT the vendor CLI (launcher.CliPath) — the review agent runs `kcap mcp review` to
            // talk to the review MCP tools.
            ReviewLaunch: ctx is { IsReview: true, Review: { } reviewArgs }
                ? await ReviewLaunchBuilder.BuildAsync(ctx.Vendor, ctx.CapacitorPath, ctx.ServerUrl ?? "", reviewArgs.Owner, reviewArgs.Repo, reviewArgs.PrNumber)
                : null,
            Account: ctx.Account
        ) {
            McpAllowlist = ctx.McpAllowlist,
            Work           = ctx.Work,
            CodexPosture   = ctx.CodexPosture,
            PermissionMode = ctx.PermissionMode,
            PinnedSessionId = ctx.PinnedSessionId,
            ResumeSessionId = ctx.ResumeSessionId,
            AttachmentsDirectory = ctx.AttachmentsDirectory,
            ContextServer   = ctx.ContextServer,
            Posture         = ctx.Posture,
        };

        var owned = launcherCtx.Work == Core.LocalIpc.WorkLocation.OwnedWorktree;
        var before = owned ? WorktreeManager.StampDaemonPaths(launcherCtx.Worktree.Path) : null;
        try {
            launcher.Prepare(launcherCtx);
        } catch (UnattendedReviewPolicyException) {
            throw;
        } catch (CodexHooksNotInstalledException) {
            // Propagate — the orchestrator maps this to LaunchFailed + worktree cleanup.
            throw;
        } catch (Exception ex) {
            LogPrepareSoftFailure(ex, ctx.AgentId);
        } finally {
            if (owned) WorktreeManager.RecordDaemonBaseline(launcherCtx.Worktree.Path, before);
        }

        var launchArgs = launcher.BuildArgs(launcherCtx);

        string? launchPrompt = null;
        if (launcherCtx.Prompt is { Length: > 0 } prompt
            && launchArgs.Args.Contains(prompt)
            && !CommandLinePrompt.StaysInline(prompt, launchArgs.Args)) {
            launcherCtx  = launcherCtx with { Prompt = null };
            launchArgs   = launcher.BuildArgs(launcherCtx);
            launchPrompt = prompt;
            LogPromptPastedAfterSpawn(ctx.AgentId, prompt.Length);
        }

        var args          = launchArgs.Args;
        var mcpConfigPath = launchArgs.McpConfigPath;

        var env = new Dictionary<string, string>();

        // A private agent gets what a --private local spawn gets: nothing that ties its session to
        // the agent on the server.
        if (!ctx.IsPrivate) {
            env[HostedAgent.RenderedVar] = HostedAgent.Rendered;
            env[HostedAgent.AgentIdVar]  = ctx.AgentId;
            HostedLaunchMarkers.ApplyOverlay(env, ctx);
        }

        // Stamp the daemon-identity markers so a restarted daemon's
        // OrphanReaper env-marker scan can reap a recordless survivor of a PRIOR incarnation of THIS
        // daemon (same KCAP_DAEMON_ID, older KCAP_DAEMON_EPOCH) — and never touch another daemon's
        // child or a live agent of the current incarnation.
        if (!string.IsNullOrEmpty(ctx.DaemonId))    env["KCAP_DAEMON_ID"]    = ctx.DaemonId;
        if (!string.IsNullOrEmpty(ctx.DaemonEpoch)) env["KCAP_DAEMON_EPOCH"] = ctx.DaemonEpoch;

        if (!string.IsNullOrEmpty(ctx.ServerUrl)) {
            env[ProfileOverrides.UrlVar] = ctx.ServerUrl;
        }

        // Tell the spawned Claude's permission-request hook where to find this daemon's local
        // SignalR bridge. Bypasses Cloudflare's HTTP timeout on the server's
        // /hooks/permission-request long-poll. CLI falls back to KCAP_URL if this var is absent
        // (e.g. older CLI builds). Its turn and session-start hooks relay through it too, which is
        // what paces and confirms the launch prompt.
        var bridged = !ctx.IsPrivate && !string.IsNullOrEmpty(ctx.DaemonBridgeUrl);
        if (bridged) {
            env[HostedAgent.BridgeUrlVar] = ctx.DaemonBridgeUrl!;
        }

        if (ctx is { RerunsCutTurn: true, ResumeSessionId: not null } && launcher.CutTurnRerunVariable is { } rerun) env[rerun] = "1";

        if (ctx is { IsReview: true, Review: { } reviewEnv }) {
            env["KCAP_REVIEW_PR"] = reviewEnv.PrNumber.ToString();
        }

        var removeEnv = ctx.Account is { } account
            ? VendorHomeEnv.Apply(env, ctx.Vendor, account, home)
            : FrozenSet<string>.Empty;

        // Read before the spawn so a throw cannot orphan the PTY. Gates the multi-CR submit spray; see
        // PtyHostedAgentRuntime.SubmitAsync.
        var disablesApprovalPrompts = launcher.DisablesApprovalPrompts(launcherCtx);
        var hooksReachDaemon        = bridged && launcher.HooksWired(launcherCtx);

        // A command left on the command line is the process's first message, ahead of anything pasted. A spawn that
        // fails leaves its entry Pending, and the session's next process resets the log anyway.
        long? inlineEntry = null;
        if (launchPrompt is null && ctx.InputLog is { } inputLog && launcherCtx.Prompt is { Length: > 0 } inline
         && args.Contains(inline) && PersonRows.IsPersonText(inline, ctx.Vendor))
            inlineEntry = inputLog.AppendPending(ctx.LaunchDispatchId is { } id ? InputAuthor.Dispatch(id, ctx.AgentId) : InputAuthor.Daemon, inline);

        var pty = ptyFactory.Spawn(launcher.CliPath, args, ctx.Worktree.Path, env, ctx.Cols, ctx.Rows, removeEnv);
        if (inlineEntry is { } written) ctx.InputLog!.MarkWritten(written);
        try {
            launcher.Spawned(launcherCtx);
        } catch (Exception ex) {
            LogPrepareSoftFailure(ex, ctx.AgentId);
        }

        var runtime = new PtyHostedAgentRuntime(ctx.Vendor, pty, time, disablesApprovalPrompts, logger,
            readyOnBracketedPaste: OperatingSystem.IsWindows(),
            bracketedPasteMeansComposerUp: launcher.BracketedPasteMeansComposerUp,
            awaitsSessionStart: hooksReachDaemon && launcher.SessionStartMeansComposerUp,
            confirmsLaunchPrompt: hooksReachDaemon,
            inputLog: ctx.InputLog,
            agentId: ctx.AgentId);

        if (launchPrompt is not null) {
            runtime.DeliverLaunchPrompt(launchPrompt, ctx.LaunchDispatchId);
            _ = LogLaunchPromptOutcomeAsync(runtime, ctx.AgentId);
        } else if (ctx.ResumeSessionId is not null) {
            runtime.HoldInputUntilReady();
        }

        return new HostedRuntimeStart(runtime, mcpConfigPath);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Launcher Prepare soft-failure for agent {AgentId} (continuing)")]
    partial void LogPrepareSoftFailure(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Agent {AgentId} receives its {Length}-character prompt through the PTY after spawn")]
    partial void LogPromptPastedAfterSpawn(string agentId, int length);

    /// <summary>An agent that never received its task leaves no other trace, so the paste and what
    /// became of it are both logged here.</summary>
    async Task LogLaunchPromptOutcomeAsync(PtyHostedAgentRuntime runtime, string agentId) {
        var                 delivery  = runtime.LaunchPromptDelivery!;
        var                 submitted = runtime.LaunchPromptSubmitted;
        var                 confirm   = PtyHostedAgentRuntime.LaunchPromptConfirmWait.TotalSeconds;
        LaunchPromptOutcome outcome;

        try {
            if (runtime.LaunchPromptOverdue is { } overdue
             && await Task.WhenAny(overdue, submitted, delivery).ConfigureAwait(false) == overdue) LogLaunchPromptHeld(agentId, confirm);

            await Task.WhenAny(submitted, delivery).ConfigureAwait(false);

            if (submitted.IsCompletedSuccessfully) {
                if (await submitted.ConfigureAwait(false)) LogLaunchPromptSubmitted(agentId);
                else LogLaunchPromptPastedBlind(agentId, PtyHostedAgentRuntime.LaunchPromptMaxWait.TotalSeconds);
            }

            outcome = await delivery.ConfigureAwait(false);
        } catch (Exception ex) {
            LogLaunchPromptFaulted(ex, agentId);

            return;
        }

        switch (outcome) {
            case LaunchPromptOutcome.Delivered or LaunchPromptOutcome.DeliveredAfterMaxWait:
                LogLaunchPromptUnchecked(agentId); break;
            case LaunchPromptOutcome.Confirmed:              LogLaunchPromptConfirmed(agentId); break;
            case LaunchPromptOutcome.ConfirmedAfterResubmit: LogLaunchPromptConfirmedAfterResubmit(agentId, confirm); break;
            case LaunchPromptOutcome.NotConfirmed:           LogLaunchPromptNotConfirmed(agentId, confirm); break;
            case LaunchPromptOutcome.AgentExited:            LogLaunchPromptAgentExited(agentId); break;
            case LaunchPromptOutcome.WriteFailed:            LogLaunchPromptWriteFailed(agentId); break;
            default:                                         LogLaunchPromptWithdrawn(agentId, outcome); break;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId}'s launch prompt was pasted and submitted")]
    partial void LogLaunchPromptSubmitted(string agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId} received its launch prompt: its hooks reported the turn it started")]
    partial void LogLaunchPromptConfirmed(string agentId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId}'s hooks do not report to this daemon, so its launch prompt was not checked for arrival")]
    partial void LogLaunchPromptUnchecked(string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} received its launch prompt only after Enter was sent again: no turn was reported within {Seconds}s of the first")]
    partial void LogLaunchPromptConfirmedAfterResubmit(string agentId, double seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId}'s launch prompt was not seen to arrive: no turn was reported within {Seconds}s of either Enter, and it may be sitting unsent in the composer")]
    partial void LogLaunchPromptNotConfirmed(string agentId, double seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} has not reported SessionStart after {Seconds}s, so its launch prompt stays held: it may be waiting for input in its terminal")]
    partial void LogLaunchPromptHeld(string agentId, double seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} never settled ready for input; its launch prompt was pasted after {Seconds}s")]
    partial void LogLaunchPromptPastedBlind(string agentId, double seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId} exited before it received its launch prompt")]
    partial void LogLaunchPromptAgentExited(string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId}'s launch prompt could not be written to its PTY")]
    partial void LogLaunchPromptWriteFailed(string agentId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Agent {AgentId}'s launch prompt was withdrawn ({Outcome})")]
    partial void LogLaunchPromptWithdrawn(string agentId, LaunchPromptOutcome outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {AgentId}'s launch prompt delivery faulted")]
    partial void LogLaunchPromptFaulted(Exception ex, string agentId);
}
