using System.Diagnostics;
using System.Text;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Harness.Antigravity;

/// <summary>
/// A turn process that can explain, after the fact, why it produced no protocol traffic. Kept off
/// <see cref="IAgyTurnProcess"/> — the runtime never needs it, only the launch path does, and a
/// runtime-visible diagnostics channel would invite exactly the kind of per-turn text accumulation
/// this deliberately bounds.
/// </summary>
internal interface IAgyTurnDiagnostics {
    /// <summary>A bounded capture of whatever the child wrote outside the NDJSON protocol (stderr,
    /// plus stdout lines that were not JSON at all), or null if it wrote nothing. Read once, on a
    /// failed launch, to turn "no <c>init</c> arrived" into a reason an operator can act on.</summary>
    string? Diagnostics { get; }
}

/// <summary>
/// <see cref="IHostedAgentRuntimeFactory"/> for Antigravity's CLI (<c>agy</c>), as an unattended
/// review-flow reviewer and an interactive hosted agent, over the exec-per-turn
/// <see cref="AntigravityHostedAgentRuntime"/>.
/// <para>The two shapes differ only in <c>--dangerously-skip-permissions</c> (hosted) and the home's
/// settings and injected MCP surface (review). Both run under an isolated <c>HOME</c>: under the operator's home the hook
/// lane would capture the session a second time. A PR review (<c>ctx.IsReview</c>) is refused.</para>
/// <para><see cref="StartAsync"/> does not return until turn 1's <c>init</c> has resolved the
/// conversation id, because the orchestrator reads <c>transcript.AcpSessionId</c> as soon as a launch
/// returns and would otherwise bind the transcript to <c>""</c> forever.</para>
/// <para>Binary presence and the build minimum gate both shapes; consent
/// (<c>KCAP_ANTIGRAVITY_UNATTENDED_REVIEWER</c>) gates only a review, which is cross-principal. Auth is
/// deliberately not an advertisement gate, so a launch without usable auth fails with a coded remedy
/// rather than the vendor vanishing from the list. No borrowed lane.</para>
/// </summary>
/// <param name="turnSource">Test seam; null spawns the real <see cref="AgyTurnProcess"/>.</param>
/// <param name="binaryExists">Test seam; null resolves the binary through <c>PATH</c>.</param>
/// <param name="resolveVersion">Test seam; null asks the configured binary. The minimum it is compared
/// against is a real record on disk.</param>
/// <param name="windowsHost">Test seam; null reads the ambient OS.</param>
internal sealed partial class AntigravityHostedAgentRuntimeFactory(
        DaemonConfig                                                     config,
        ILoggerFactory                                                   loggerFactory,
        TimeProvider                                                     time,
        Func<AgyTurnSpawn, CancellationToken, Task<IAgyTurnProcess>>?    turnSource = null,
        Func<string, bool>?                                              binaryExists = null,
        Func<string, string?>?                                           resolveVersion = null,
        // agy's own model-list command; null publishes no catalog.
        ICliModelList?                                                   modelList = null,
        // Asks the daemon to re-probe the named vendor's catalog alone; null never asks.
        Action<string>?                                                  requestCatalogRefresh = null,
        bool?                                                            macHost = null,
        bool?                                                            windowsHost = null
    ) : IHostedAgentRuntimeFactory {
    readonly ILogger _logger = loggerFactory.CreateLogger<AntigravityHostedAgentRuntimeFactory>();

    readonly Func<AgyTurnSpawn, CancellationToken, Task<IAgyTurnProcess>> _turnSource =
        turnSource ?? ((spawn, _) => Task.FromResult<IAgyTurnProcess>(
            new AgyTurnProcess(
                WindowsLaunchCommand.Apply(spawn.Psi, config.Binaries), spawn.Prompt,
                loggerFactory.CreateLogger<AgyTurnProcess>(), time)));

    readonly Func<string, bool> _binaryExists =
        binaryExists ?? (path => config.Binaries.Finds(path));

    readonly Func<string, string?> _resolveVersion =
        resolveVersion ?? (path => new VendorVersionResolver(config.Binaries).Resolve(path));

    readonly bool _macHost = macHost ?? OperatingSystem.IsMacOS();

    readonly bool _windowsHost = windowsHost ?? OperatingSystem.IsWindows();


    /// <summary>The vendor token, never <c>agy</c>: the server routes on this exact string and the
    /// capture side already knows <c>antigravity</c>. <c>agy</c> is only ever a binary name.</summary>
    public string Vendor => "antigravity";

    public string CliPath => config.AntigravityPath;

    public bool IsAvailable() => _binaryExists(config.AntigravityPath);

    public Task<IReadOnlyList<VendorModelOption>?> ProbeModelsAsync(CancellationToken ct) =>
        modelList is null
            ? Task.FromResult<IReadOnlyList<VendorModelOption>?>(null)
            : CliModelListProbe.RunAsync(
                Vendor, () => config.Binaries.Resolve(config.AntigravityPath), modelList,
                CliModelListProbe.DirectoryFor(config.Store.StateDirectory(config.Name), Vendor),
                config.Binaries, time, _logger, ct,
                retry: () => requestCatalogRefresh?.Invoke(Vendor));

    public IReadOnlyList<string> CatalogFingerprintPaths => modelList?.FingerprintPaths ?? [];

    public bool SupportsUnattended => DescribeUnattendedSupport().Supported;

    /// <summary>Every launch this runtime serves runs under the per-launch isolated <c>HOME</c>
    /// <see cref="StartAsync"/> creates, and an MCP server is spawned as the vendor's child, so the
    /// result channel inherits it and finds no token store. Unconditional rather than borrowed-scoped:
    /// this runtime refuses a borrowed workspace outright and redirects <c>HOME</c> regardless, which
    /// is exactly why a borrowed-ness predicate could not reach it.</summary>
    public bool ReviewFlowRedirectsHome => true;

    /// <summary>A resume reopens the conversation from the agent's own home, which a keep-agents shutdown leaves in
    /// place (<see cref="AntigravityAgentHome"/>).</summary>
    public bool SupportsRestartResume(string? runtimeTransport) => true;

    public void ReleaseResumeState(string agentId) => AntigravityAgentHome.Release(ReviewerStateDir(config), agentId, _logger);

    /// <summary>
    /// Advertisement keeps the FULL ladder, consent included, because advertising is specifically an
    /// offer to REVIEW unattended — the one thing the consent flag governs. A daemon that advertised
    /// without consent would be offering exactly what its operator never opted into, and the server
    /// refuses an unadvertised reviewer, so this is also the only seam that can withhold one.
    ///
    /// <para>Every refusal here carries a reason, because this vendor DOES offer unattended hosting:
    /// the <see langword="null"/> case in <see cref="UnattendedSupport"/> is for a vendor that never
    /// claimed it, which is not this one. The reason names the switch an operator can act on.</para>
    /// </summary>
    public UnattendedSupport DescribeUnattendedSupport() {
        var withheld = LaunchRefusal(reviewFlow: true, out var probeFailed);

        return new(withheld is null, withheld, probeFailed);
    }

    /// <summary>Why this daemon refuses to launch <c>agy</c> for a launch of this shape, or null. The one
    /// place the ladder is written: advertisement and launch both read it, since an explicit
    /// <c>vendor: "antigravity"</c> request reaches a launch without consulting advertisement.
    /// <para>Verdicts and texts come from <see cref="AntigravityReviewerCapability"/>. The missing-binary
    /// arm is checked first, so a daemon without <c>agy</c> is told so rather than that its version could
    /// not be read. Not cached, so a binary installed or an affirmation taken while the daemon runs counts on
    /// the next decision.</para></summary>
    /// <param name="reviewFlow">Whether this is an unattended review, the only shape consent governs. A
    /// hosted launch's caller is always the daemon's owner, so it has no cross-principal exposure. The
    /// binary and build arms apply to both, since both depend on the isolated <c>HOME</c>.</param>
    internal string? LaunchRefusal(bool reviewFlow) => LaunchRefusal(reviewFlow, out _);

    string? LaunchRefusal(bool reviewFlow, out bool probeFailed) {
        probeFailed = false;
        // The one parameterised arm. `true` for a hosted launch means "consent is not a question
        // here", so Decide's consent arm cannot fire and the ladder continues at the binary.
        var consented = !reviewFlow || config.AntigravityUnattendedReviewerEnabled;

        // Consent decided with NO probe and NO filesystem read. Decide short-circuits it before it
        // looks at a version, but C# evaluates arguments first — so reading the record or probing agy
        // inline here would do both for a daemon that switched the reviewer off, which is exactly what
        // the consent arm's short-circuit exists to prevent. A null installed version can only yield
        // that arm or VersionUnresolved (the shared comparison checks the installed side first), so
        // that verdict is precisely "consent passed".
        var beforeProbe = AntigravityReviewerCapability.Decide(
            consented, installedVersion: null, minimumVersion: null);

        if (beforeProbe != AntigravityReviewerDecision.VersionUnresolved)
            return AntigravityReviewerCapability.DenialReason(
                beforeProbe, null, null, config.AntigravityPath);

        if (!IsAvailable())
            return $"antigravity_reviewer_binary_missing: '{config.AntigravityPath}' does not resolve to "
                 + "an executable. Install the Antigravity CLI (the `agy` binary — the IDE alone is not "
                 + $"enough), or set {HarnessId.Antigravity.PathEnvVar} to its location.";

        // ONCE: the verdict and its explanation both need the version, and resolving it per consumer
        // spawns the vendor binary twice to produce one refusal.
        var installed = _resolveVersion(config.AntigravityPath);
        probeFailed = string.IsNullOrEmpty(installed);
        var minimum   = VersionStoreFor(config).Affirmed;

        var decision = AntigravityReviewerCapability.Decide(consented, installed, minimum);

        return decision == AntigravityReviewerDecision.Allowed
            ? null
            : AntigravityReviewerCapability.DenialReason(
                decision, installed, minimum, config.AntigravityPath);
    }

    /// <summary>The daemon-owned record of the oldest <c>agy</c> build this daemon will run — the same
    /// shared store Kiro and Gemini use, keyed by vendor, under this daemon's own state root. Read
    /// through here rather than constructed at each site so the seeding path in <c>DaemonRunner</c>,
    /// the <c>affirm</c> verb and this gate cannot end up pointing at different files.</summary>
    internal static ReviewerVersionStore VersionStoreFor(DaemonConfig config) =>
        new(ReviewerStateDir(config), DaemonRunner.AntigravityVendor);

    public async Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) {
        // A THIRD launch shape. Everything hosted below keys off !ctx.IsReviewFlow, which is true for
        // LaunchKind.Default AND LaunchKind.Review — so without this a PR-review launch takes the
        // hosted arm and runs with --dangerously-skip-permissions, an EMPTY MCP surface and no review
        // system prompt, because only PtyHostedAgentRuntimeFactory builds LauncherContext.ReviewLaunch
        // (the `kcap mcp review` config and that prompt). A PR-review agent silently missing every
        // review tool is worse than none; refuse it.
        //
        // FIRST, ahead of the containment ladder: no install, affirmation or consent can make this
        // shape work, so an operator should read that rather than a remedy that would not help.
        if (ctx.IsReview)
            throw new InvalidOperationException(
                "antigravity_pr_review_unsupported: this runtime hosts interactive agents and "
              + "review-flow reviewers only. A PR review needs the `kcap mcp review` tool surface and "
              + "review prompt, which only the PTY launchers build — launch the PR review with Claude.");

        // ONE ladder, told which shape of launch it is judging. Every arm but consent applies to both
        // — they protect the per-launch isolated home below, which a hosted launch relies on exactly
        // as a review does. Defence in depth for a review (the orchestrator's unattended gate runs
        // first, but an explicit `vendor: "antigravity"` request can reach a factory without
        // consulting advertisement), and the whole gate for a hosted launch, whose vendor is
        // advertised on binary presence alone.
        if (LaunchRefusal(ctx.IsReviewFlow) is { } refusal) throw new InvalidOperationException(refusal);

        // A property of THIS RUNTIME, not of reviews: there is no sandbox-exec substrate here, so
        // nothing bounds what a launch could read out of a checkout it does not own. Worded for either
        // shape — a borrowed request is review-only today, but the guard reads ctx.Work, not IsReviewFlow.
        if (ctx.Work != WorkLocation.OwnedWorktree)
            throw new InvalidOperationException(
                "antigravity_reviewer_requires_owned_worktree: this runtime has no containment "
              + "strategy for a borrowed workspace, so it runs only in a daemon-owned worktree.");

        // Canonical wire names: agy's MCP surface is the file this launch writes, not a name-matched
        // allowlist the reviewed repository could impersonate an entry in, so the per-launch aliasing
        // Gemini and Kiro need buys nothing here. Overwritten for BOTH shapes, so a caller-supplied
        // identity can never reach a launch of either kind.
        ctx = ctx with { LaunchIdentity = LaunchIdentity.ForLaunch(aliasResultChannel: false) };

        // Both the result channel AND its fail-closed validation are review-only — the same split
        // AcpHostedAgentRuntimeFactory.ValidateAndBuildReviewFlowMcp draws. A hosted agent has no flow
        // to report to, so injecting kcap-flow-result would hand it a tool it can only call
        // meaninglessly, and validating that channel's inputs would refuse a hosted launch for a
        // channel it never needed. The allowlist is the review-flow DEFINITION's, so its rejection is
        // review-only for the same reason.
        //
        // The hosted arm forwards ctx.McpServers, mirroring the ACP factory's hosted arm. No caller
        // populates that field today (see its comment on RuntimeStartContext), so a hosted launch's
        // surface is empty — deliberately, because nothing is offered, rather than by a drop here.
        var injected = ctx.IsReviewFlow ? BuildReviewFlowMcp(ctx) : ctx.McpServers ?? [];

        LogLaunching(ctx.AgentId, ctx.Worktree.Path, ctx.IsReviewFlow);

        // Created BEFORE any child exists, and owner-only from its first instant — the agent's own
        // conversation state lands in it. Its ABSENCE of a kcap plugin directory is what keeps capture
        // single-lane; the injected mcp_config.json is the agent's whole MCP surface.
        //
        // Kept for interactive launches too, and for the capture reason rather than a stdout one:
        // measured, a run under the operator's real HOME is recorded a SECOND time by the hook lane as
        // its own watcher session, while this runtime is already the transcript source. An inherited
        // HOME would duplicate capture, not add it.
        var model = ResolveModel(config, ctx);

        ctx.Journal?.Open(ctx.Worktree.Path, model);

        // After everything that can fail without a runtime to release it: from here the home is in use.
        var stateDir = ReviewerStateDir(config);
        var resume   = IsResume(ctx);
        var home     = CreateLaunchHome(config, ctx.AgentId, injected, ctx.IsReviewFlow, resume, _macHost, _windowsHost, _logger);

        // Recorded so a failed launch can explain ITSELF — an unauthenticated agy produces no `init`,
        // and "the conversation id never arrived" is not a reason anyone can act on.
        IAgyTurnProcess? firstTurnProcess = null;

        async Task<IAgyTurnProcess> SpawnTurnAsync(string prompt, string? conversationId, CancellationToken turnCt) {
            var psi     = BuildTurnPsi(config, ctx, conversationId, home, _windowsHost);
            var process = await _turnSource(new AgyTurnSpawn(psi, prompt), turnCt).ConfigureAwait(false);

            firstTurnProcess ??= process;

            return process;
        }

        var runtime = new AntigravityHostedAgentRuntime(
            spawnTurn: SpawnTurnAsync,
            logger: loggerFactory.CreateLogger<AntigravityHostedAgentRuntime>(), timeProvider: time,
            agentId: ctx.AgentId,
            model: model,
            cwd: ctx.Worktree.Path,
            launchDeadline: TimeSpan.FromSeconds(Math.Max(1, config.AntigravityReviewerLaunchTimeoutSeconds)),
            turnDeadline: TimeSpan.FromSeconds(Math.Max(1, config.AntigravityReviewerTurnTimeoutSeconds)),
            onDisposed: HomeDisposal(ctx, home, stateDir, _logger),
            journal: ctx.Journal,
            resumeConversationId: ctx.ResumeSessionId);

        // MUST precede the first turn: a clock assigned later makes every stamp inside the launch a
        // silent no-op, and the reaper then judges this reviewer from an empty record.
        runtime.ActivityClock = ctx.ActivityClock;

        // ONE absolute budget across spawn → `init`, linked to the caller's token so a real shutdown
        // still wins and is never misreported as a timeout. This is what turns the measured
        // unauthenticated shapes — an immediate error, or an OAuth URL followed by a 60-second
        // interactive wait — into a bounded failure.
        using var launchCap      = new CancellationTokenSource(
            TimeSpan.FromSeconds(Math.Max(1, config.AntigravityReviewerLaunchTimeoutSeconds)), time);
        using var launchDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct, launchCap.Token);

        // A dispose racing this launch can already have closed the turn queue; a first launch still
        // proceeds to the barrier below, which is where that shows up as a real failure.
        try { await runtime.SendUserInputAsync(ctx.Prompt ?? "").ConfigureAwait(false); }
        catch (InputNotAdmittedException ex) { _logger.LogDebug(ex, "Antigravity: initial prompt not queued — the runtime is already being torn down."); }

        // A resume already knows its id, and its turn is held until the orchestrator releases it; the
        // orchestrator then judges the reopen by the runtime's Reopening.
        if (resume) return new HostedRuntimeStart(runtime, McpConfigPath: null, Transcript: runtime);

        try {
            // The ordering guarantee. SendUserInputAsync returns as soon as the turn is enqueued, and
            // WaitForTurnIdleAsync is not a substitute (its enqueue→gate hand-off is itself async), so
            // this barrier is the only thing standing between the orchestrator and a transcript bound
            // to "".
            await runtime.WaitForConversationIdAsync(launchDeadline.Token).ConfigureAwait(false);
        } catch (Exception ex) {
            // The launch is over either way; leaving the child alive would leave an unreapable reviewer
            // holding a daemon slot, and leaving the home would leave review context on disk that
            // nobody downstream will ever dispose for us. DisposeAsync does both (it terminates, joins
            // the worker, then runs onDisposed).
            await runtime.DisposeAsync().ConfigureAwait(false);

            if (!ctx.IsReviewFlow) ReleaseResumeState(ctx.AgentId);

            // A genuine shutdown propagates AS a cancellation. Dressing it up as a launch failure
            // would put a coded reviewer error in the record for every agent in flight when the
            // daemon stopped, and send an operator looking for a fault that never happened.
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;

            throw DescribeLaunchFailure(ex, firstTurnProcess, ct, launchDeadline.Token);
        }

        // The runtime IS the transcript source, so the orchestrator binds and forwards without
        // downcasting Runtime. McpConfigPath stays null deliberately: this launch's mcp config lives
        // INSIDE the home, and the home's own disposal owns it — reporting it separately would have
        // the orchestrator delete a file out of a directory it knows nothing about.
        return new HostedRuntimeStart(runtime, McpConfigPath: null, Transcript: runtime);
    }

    /// <summary>Whether this launch reopens a hosted agent's conversation. A reviewer always starts afresh.</summary>
    internal static bool IsResume(RuntimeStartContext ctx) => !ctx.IsReviewFlow && ctx.ResumeSessionId is not null;

    /// <summary>What a runtime does with its home once its children are confirmed gone: a reviewer's goes, since it
    /// holds review context; a hosted agent's stays for <see cref="AntigravityAgentHome.Release"/>.</summary>
    internal static Action HomeDisposal(RuntimeStartContext ctx, string home, string stateDir, ILogger log) =>
        ctx.IsReviewFlow ? () => AntigravityReviewerHome.Delete(home, stateDir, log) : () => AntigravityAgentHome.Vacate(home);

    /// <summary>The launch's home, ready for a turn: a reviewer's per launch, a hosted agent's per agent and reused
    /// when <paramref name="resume"/>, and in use until its runtime vacates it. The launch and the live containment
    /// check both build it here, so the check certifies the home a launch actually gets.</summary>
    internal static string CreateLaunchHome(
            DaemonConfig config, string agentId, IReadOnlyList<AcpMcpServerSpec> injected, bool reviewFlow,
            bool resume, bool macHost, bool windowsHost, ILogger log) {
        var stateDir = ReviewerStateDir(config);

        // The grant is review-only for the same reason the result channel is: a hosted launch already
        // runs with --dangerously-skip-permissions, so an allow-rule for it would be dead config, and
        // its injected servers are a caller's rather than a review definition's.
        var home = reviewFlow
            ? AntigravityReviewerHome.Create(stateDir, config.DaemonEpoch ?? "unpinned", agentId, injected,
                grantInjectedMcpTools: true, log)
            : AntigravityReviewerHome.CreateAt(stateDir, AntigravityAgentHome.PathFor(stateDir, agentId), injected,
                grantInjectedMcpTools: false, reuse: resume, log);

        // Created here rather than left to agy: the temp and profile directories the environment names
        // must exist before the child writes into them, and they sit inside the home so they inherit its
        // restriction and are removed with it.
        foreach (var dir in LaunchDirectoriesIn(home, windowsHost)) Directory.CreateDirectory(dir);

        if (macHost && !Path.Exists(Path.Combine(home, "Library", "Keychains"))) AntigravityHomeKeychain.Apply(config.Home.Path, home, log);

        if (!reviewFlow) AntigravityAgentHome.Occupy(home);

        return home;
    }

    /// <summary>The reviewer's injected MCP surface — the <c>kcap-flow-result</c> submit channel plus
    /// the flow definition's allowlist — or a throw naming what makes it undeliverable. Called for a
    /// review flow ONLY: every refusal in here describes a review, and a hosted launch that hit one
    /// would be refused for machinery it has no use for.
    ///
    /// <para>Fails closed rather than launching a reviewer with a missing or partial channel: such a
    /// reviewer starts, runs and can never report, so the flow waits for a verdict that cannot
    /// arrive.</para></summary>
    internal static IReadOnlyList<AcpMcpServerSpec> BuildReviewFlowMcp(RuntimeStartContext ctx) {
        // A blank agent id would still yield a non-empty server list and slip past a count-only guard,
        // so all three result-channel inputs are checked — a dead channel wedges the round.
        if (string.IsNullOrWhiteSpace(ctx.ServerUrl) || string.IsNullOrWhiteSpace(ctx.CapacitorPath)
         || string.IsNullOrWhiteSpace(ctx.AgentId))
            throw new InvalidOperationException(
                "antigravity_reviewer_result_channel_incomplete: cannot inject the kcap-flow-result "
              + "channel (missing server url / kcap path / agent id).");

        // This runtime DECLARES that its reviews redirect HOME (see ReviewFlowRedirectsHome), so a
        // review reaching here without brokered delivery means that declaration was not honoured —
        // the same code-level-invariant shape as AcpHostedAgentRuntimeFactory.ValidateBorrowedArtifact.
        // The alternative to failing is a reviewer that reads its context, reasons, and can never
        // report: the round then burns its whole timeout with no error anywhere.
        if (!ctx.RequiresBrokeredResultDelivery)
            throw new InvalidOperationException(
                "antigravity_reviewer_result_delivery_unbrokered: this reviewer runs under a "
              + "per-launch isolated HOME, so its result channel has no token store to authenticate "
              + "from and must be launched with a daemon-brokered delivery capability.");

        if (!KcapMcpRegistry.TryResolveReviewFlowAllowlist(ctx.McpAllowlist, out var allowlistServerIds, out var rejected))
            throw new InvalidOperationException(
                $"antigravity_reviewer_mcp_allowlist_rejected: '{rejected}' is not an auto-approvable "
              + "read-only server.");

        return AcpReviewFlowMcp.Build(ctx, allowlistServerIds);
    }

    /// <summary>
    /// Turns a failed handshake into a reason an operator can act on. The auth arm is
    /// <b>non-retryable and names both ways in</b>: agy's own sign-in where the launch can reach it,
    /// and the kcap command that derives the ADC variables, since every CLI-driven daemon start
    /// (<c>daemon start</c>, <c>-d</c>, <c>service install</c>) derives them the same way.
    ///
    /// <para><b>Naming GOOGLE_APPLICATION_CREDENTIALS is still load-bearing.</b> ADC's default
    /// location hangs off <c>HOME</c> (<c>%APPDATA%</c> on Windows), and this launch redirects both to a
    /// per-launch state directory, so the credential <c>gcloud auth application-default login</c> wrote
    /// is invisible to the child unless the path is explicit.</para>
    ///
    /// <para>The daemon deliberately does NOT synthesize the path from its own <c>HOME</c>. Per the
    /// borrowed-review auth design it never goes <i>looking</i> for a credential — it forwards what the
    /// CLI derived at spawn time and nothing else.</para>
    /// </summary>
    static InvalidOperationException DescribeLaunchFailure(
            Exception cause, IAgyTurnProcess? firstTurn, CancellationToken callerToken, CancellationToken launchToken) {
        // Ahead of the auth arm: a build that rejects the flag prints its whole usage text after the
        // error, and nothing guarantees that text never matches an auth pattern.
        if (firstTurn is IAgyTurnDiagnostics { Diagnostics: { } rejected } && LooksLikeUnknownInputFormat(rejected))
            return new InvalidOperationException(
                "antigravity_reviewer_agy_too_old: this agy does not accept --input-format, which the "
              + "daemon needs to hand it a prompt on stdin instead of on its command line, where any "
              + "local user could read it. agy 1.1.15 added the flag: run `agy update`.",
                cause);

        if (firstTurn is IAgyTurnDiagnostics { Diagnostics: { } diagnostics } && LooksLikeAuthFailure(diagnostics))
            return new InvalidOperationException(
                "antigravity_reviewer_auth_unavailable: agy could not authenticate, and a daemon-hosted "
              + "agy has no way to complete an interactive login (its stdin carries only the prompt). "
              + "On macOS and Windows a hosted agy uses agy's own sign-in: run `agy` once in a terminal as "
              + "this daemon's user and sign in. A daemon carrying AGY_ADC_AUTH=1 puts agy on Google Cloud "
              + "credentials instead, so to use the sign-in re-run `kcap daemon service install`, or stop "
              + "and start the daemon, from a shell without AGY_ADC_AUTH. To use Google Cloud credentials "
              + "instead, the only way on Linux: `gcloud auth application-default login`, set a project "
              + "(`gcloud config set project <id>`), then stop and start the daemon (`kcap daemon stop` then "
              + "`kcap daemon start` or `-d`), or on macOS and Linux re-run `kcap daemon service install`. On "
              + "macOS and Windows set AGY_ADC_AUTH=1 for that command; a Windows service cannot carry the "
              + "credentials path, so there it has to be a daemon you start yourself. That derives "
              + "GOOGLE_APPLICATION_CREDENTIALS and GOOGLE_CLOUD_PROJECT; the explicit credentials path matters "
              + "even though ADC has a default location, because the launch redirects HOME and that default "
              + "is not visible to it.",
                cause);

        if (launchToken.IsCancellationRequested && !callerToken.IsCancellationRequested)
            return new InvalidOperationException(
                "antigravity_reviewer_launch_timeout: agy did not report a conversation within the "
              + "launch deadline. The child was terminated and its isolated home removed. An "
              + "unauthenticated agy can sit on an interactive login prompt rather than failing, which "
              + "is the shape this bound exists for.",
                cause);

        return new InvalidOperationException(
            "antigravity_reviewer_launch_failed: agy's first turn ended without reporting a "
          + "conversation id, so there is no session to bind a transcript to.",
            cause);
    }

    /// <summary>
    /// Whether a child's non-protocol output is the authentication signal. Substring, deliberately
    /// loose, and never the sole basis for anything destructive: the two measured shapes are an
    /// immediate <c>authentication required</c> error and an OAuth URL followed by an interactive
    /// wait, and both only ever change which REASON a launch that already failed reports.
    /// </summary>
    internal static bool LooksLikeAuthFailure(string? diagnostics) =>
        diagnostics is { Length: > 0 } text
     && (text.Contains("authentication required", StringComparison.OrdinalIgnoreCase)
      || text.Contains("log in", StringComparison.OrdinalIgnoreCase)
      || text.Contains("oauth", StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a child refused <c>--input-format</c>, which agy builds before 1.1.15 do not
    /// have. Go's flag parser names the flag it does not know with one dash or two depending on the
    /// build, so the match is on the name and the verdict rather than the whole line.</summary>
    internal static bool LooksLikeUnknownInputFormat(string? diagnostics) =>
        diagnostics is { Length: > 0 } text
     && text.Contains("input-format", StringComparison.OrdinalIgnoreCase)
     && (text.Contains("not defined", StringComparison.OrdinalIgnoreCase)
      || text.Contains("unknown flag", StringComparison.OrdinalIgnoreCase));

    /// <summary>The effective reviewer model — the launch's own override, else the daemon-wide
    /// default. ONE derivation, read by both the argv builder and the runtime's
    /// <c>ResolvedModel</c>, so the model we report can never differ from the model we passed.
    /// Mirrors the <c>"default"</c> sentinel convention the rest of the daemon already uses for
    /// "no override requested".</summary>
    internal static string? ResolveModel(DaemonConfig config, RuntimeStartContext ctx) {
        var model = !string.IsNullOrEmpty(ctx.Model) && !string.Equals(ctx.Model, "default", StringComparison.OrdinalIgnoreCase)
            ? ctx.Model
            : config.AntigravityModel;

        return model is not null && !string.IsNullOrEmpty(ctx.Effort) ? AntigravityModelIds.WithoutEffort(model) : model;
    }

    /// <summary>This daemon's own reviewer state directory — the same <c>{StateDir}/{name}</c> shape
    /// the ACP reviewers use, so a reviewer home and a consent decision live under one owner-only root
    /// per daemon. Per DAEMON, never shared: the home sweep's safety depends on every directory in its
    /// root belonging to this daemon.</summary>
    internal static string ReviewerStateDir(DaemonConfig config) => config.Store.StateDirectory(config.Name);

    internal static string TempDirIn(string home) => Path.Combine(home, "tmp");

    /// <summary><c>%APPDATA%</c> for a Windows launch, where a real profile puts it.</summary>
    internal static string RoamingAppDataIn(string home) => Path.Combine(home, "AppData", "Roaming");

    /// <summary><c>%LOCALAPPDATA%</c> for a Windows launch, where a real profile puts it.</summary>
    internal static string LocalAppDataIn(string home) => Path.Combine(home, "AppData", "Local");

    /// <summary>Every directory the launch environment points agy at, which must exist before it runs.</summary>
    internal static IReadOnlyList<string> LaunchDirectoriesIn(string home, bool windowsHost) {
        if (!windowsHost) return [TempDirIn(home)];

        return [TempDirIn(home), RoamingAppDataIn(home), LocalAppDataIn(home)];
    }

    /// <summary>
    /// Points every variable <c>agy</c> could derive a per-user directory from at the per-launch home,
    /// so neither its own state nor anything a library caches lands in the operator's profile.
    ///
    /// <para><c>agy</c> is a Go binary. On Windows Go's home is <c>USERPROFILE</c>, its config and cache
    /// directories are <c>APPDATA</c> and <c>LOCALAPPDATA</c>, and its temp directory is <c>TMP</c> then
    /// <c>TEMP</c>; <c>HOME</c> and <c>HOMEDRIVE</c>/<c>HOMEPATH</c> are what other home lookups read
    /// first. <c>PATH</c>, <c>SystemRoot</c> and the <c>ProgramFiles</c> family stay inherited so the
    /// binary and the OS it needs still resolve. The XDG base directories are dropped everywhere: on
    /// Linux Go's config and cache directories honour them ahead of <c>HOME</c>.</para>
    /// </summary>
    internal static void RedirectUserDirectories(IDictionary<string, string?> env, string home, bool windowsHost) {
        env["HOME"]   = home;
        env["TMPDIR"] = TempDirIn(home);

        foreach (var xdg in XdgBaseDirectoryVars) env.Remove(xdg);

        if (!windowsHost) return;

        env["USERPROFILE"]  = home;
        env["APPDATA"]      = RoamingAppDataIn(home);
        env["LOCALAPPDATA"] = LocalAppDataIn(home);
        env["TEMP"]         = TempDirIn(home);
        env["TMP"]          = TempDirIn(home);

        // A drive-letter home splits the way Windows splits a profile; any other shape cannot, so the
        // pair is dropped rather than left naming the operator's own profile.
        if (home.Length >= 3 && char.IsAsciiLetter(home[0]) && home[1] == ':' && home[2] is '\\' or '/') {
            env["HOMEDRIVE"] = home[..2];
            env["HOMEPATH"]  = home[2..];
        } else {
            env.Remove("HOMEDRIVE");
            env.Remove("HOMEPATH");
        }
    }

    static readonly string[] XdgBaseDirectoryVars = ["XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME"];

    /// <summary>
    /// Pure builder for one turn's spawn shape; the real spawn and the launch tests both use it.
    /// <para>It is never given the prompt: any local user can read a command line, so the prompt is the
    /// one stream-json line <see cref="AgyTurnProcess"/> writes to stdin. <c>-p</c> still takes a value,
    /// which agy accepts empty only alongside <c>--input-format</c>.</para>
    /// <para><c>--dangerously-skip-permissions</c> is hosted-only. A hosted run starts in agy's Auto
    /// mode, where a separate model reviews any command that would leave agy's terminal sandbox, and a
    /// refusal it cannot put to a human ends the turn. Without Auto (Windows builds that lack it fall
    /// back to Default) every edit and command is refused. The flag approves everything but agy's system
    /// command denylist. Neither mode confines reads or new files to the worktree.</para>
    /// <para>Claude's split runs the other way (bypass for its reviewer, which writes into a throwaway
    /// worktree), but an agy reviewer only needs to read: it runs in Default mode, pinned by its home's
    /// settings (<see cref="AntigravityReviewerHome"/>). Do not move the flag to the reviewer arm.</para>
    /// <para>No <c>--sandbox</c> on either arm (unprobed). <c>--print-timeout</c> is always passed so a
    /// vendor default change cannot move the bound.</para>
    /// </summary>
    internal static ProcessStartInfo BuildTurnPsi(
            DaemonConfig config, RuntimeStartContext ctx, string? conversationId, string home,
            bool? windowsHost = null) {
        var argv = new List<string> {
            "-p", "",
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--disable-slash-commands"
        };

        // Hosted only, never a reviewer — see this method's doc for what the flag does and does not
        // bound. Passed unconditionally on that arm: no caller input selects it.
        if (!ctx.IsReviewFlow) argv.Add("--dangerously-skip-permissions");

        argv.Add("--print-timeout");
        argv.Add($"{Math.Max(1, config.AntigravityReviewerTurnTimeoutSeconds)}s");

        // Absent on turn 1 (there is nothing to resume yet) and present on every turn after it — this
        // is what makes a multi-round review land as ONE conversation rather than one per round.
        if (!string.IsNullOrEmpty(conversationId)) {
            argv.Add("--conversation");
            argv.Add(conversationId);
        }

        // An unknown slug makes agy hard-fail, which is a clean audit signal rather than a silent
        // downgrade to whatever it would have picked.
        if (ResolveModel(config, ctx) is { Length: > 0 } model) {
            argv.Add("--model");
            argv.Add(model);
        }

        // agy scopes --effort to one CLI session and every turn is its own process, so each spawn carries it.
        if (!string.IsNullOrEmpty(ctx.Effort)) {
            argv.Add("--effort");
            argv.Add(ctx.Effort);
        }

        var psi = new ProcessStartInfo(config.AntigravityPath, argv) {
            WorkingDirectory = ctx.Worktree.Path,
            // Carries the prompt and is then CLOSED (see AgyTurnProcess): nothing can consume a pasted
            // OAuth code, so an unauthenticated agy fails against the launch deadline instead of
            // waiting on a human who is not there.
            RedirectStandardInput  = true,
            // agy rejects a byte-order mark ahead of its first stdin message.
            StandardInputEncoding  = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            // Also what makes the daemon's own Google credentials reach the child by inheritance —
            // they are deliberately not re-stamped below, so a rotated ADC path is read at spawn.
            UseShellExecute = false,
            CreateNoWindow  = true
        };

        AntigravityAdcFlag.Apply(psi.Environment, config.AntigravityAdcAuth);

        // Containment: every per-user directory is the per-launch isolated one, temp included, so agy's
        // writes are removed with the home rather than left in the operator's tree.
        RedirectUserDirectories(psi.Environment, home, windowsHost ?? OperatingSystem.IsWindows());

        // The home is only where a nested kcap would DERIVE its root, so an operator with
        // KCAP_CONFIG_DIR exported had agy's own hooks reading the real profile by inheritance.
        psi.Environment[ConfigRoot.ConfigDirEnvVar] = ConfigRoot.UnderHome(home).Directory;

        // GEMINI_CLI_HOME replaces the Gemini root agy derives from HOME, so an inherited one points
        // its config, MCP servers and result channel at the operator's profile, not this home.
        psi.Environment.Remove("GEMINI_CLI_HOME");

        if (!string.IsNullOrEmpty(ctx.ServerUrl)) psi.Environment[ProfileOverrides.UrlVar] = ctx.ServerUrl;

        // Without these a surviving turn child is invisible to OrphanReaper's env-marker pass — and
        // nothing fails visibly when they are omitted, which is exactly why they are stamped here
        // rather than left to the runtime.
        psi.Environment[HostedAgent.AgentIdVar] = ctx.AgentId;
        HostedLaunchMarkers.Apply(psi.Environment, ctx);
        if (!string.IsNullOrEmpty(ctx.DaemonId))    psi.Environment["KCAP_DAEMON_ID"]    = ctx.DaemonId;
        if (!string.IsNullOrEmpty(ctx.DaemonEpoch)) psi.Environment["KCAP_DAEMON_EPOCH"] = ctx.DaemonEpoch;

        return psi;
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Antigravity launch: agentId={AgentId} cwd={Cwd} reviewFlow={ReviewFlow}")]
    partial void LogLaunching(string agentId, string cwd, bool reviewFlow);
}
