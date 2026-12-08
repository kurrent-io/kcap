using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

/// <summary>
/// <see cref="IHostedAgentRuntimeFactory"/> for Antigravity on the desktop app's bundled engine, for a machine with
/// the app but no <c>agy</c>. Launches get the same refusals, per-launch home and environment as the <c>agy</c>
/// route; there is no build minimum, because a misbehaving engine fails its launch with a coded reason instead.
/// </summary>
/// <param name="findEngine">Read once per launch: a running agent keeps the engine it started on when the app updates.</param>
/// <param name="startProcess">Test seam; null starts the real engine.</param>
/// <param name="clientFor">Test seam; null talks to the engine over loopback HTTP.</param>
/// <param name="macHost">Test seam; null reads the ambient OS.</param>
internal sealed partial class AntigravityEngineRuntimeFactory(
        DaemonConfig                                                                                    config,
        ILoggerFactory                                                                                  loggers,
        TimeProvider                                                                                    time,
        Func<AntigravityAppEngine?>                                                                     findEngine,
        Func<AntigravityAppEngine, string, int, string, IDictionary<string, string?>, ILanguageServerProcess>? startProcess = null,
        Func<int, string, ILanguageServerClient>?                                                       clientFor    = null,
        bool?                                                                                           macHost      = null
    ) : IHostedAgentRuntimeFactory {
    /// <summary>Under the daemon's 30-second catalog ceiling, which abandons a probe without cancelling it.</summary>
    internal static readonly TimeSpan ProbeDeadline = TimeSpan.FromSeconds(25);

    const int LogTailBytes = 8192;

    const string TurboPreset         = "AGENT_PERMISSION_PRESET_TURBO";
    const string RequestReviewPreset = "AGENT_PERMISSION_PRESET_REQUEST_REVIEW";

    // Keyed by probe home: an abandoned probe still owns its engine until it ends, and two engines on one data folder collide.
    static readonly ConcurrentDictionary<string, byte> ProbesInFlight = new(StringComparer.Ordinal);

    /// <summary>Bounds each launch call made after the engine is ready.</summary>
    internal static readonly TimeSpan CallBound = TimeSpan.FromSeconds(30);

    // One loopback client for the daemon's life; a proxy would see the engine's CSRF token. No client-wide timeout:
    // the update stream lives as long as the agent, so every unary call carries its own bound instead.
    static readonly Lazy<HttpClient> Http = new(() =>
        new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan });

    readonly ILogger _logger  = loggers.CreateLogger<AntigravityEngineRuntimeFactory>();
    readonly bool    _macHost = macHost ?? OperatingSystem.IsMacOS();

    readonly Func<AntigravityAppEngine, string, int, string, IDictionary<string, string?>, ILanguageServerProcess> _startProcess =
        startProcess ?? ((engine, home, port, csrf, env) => LanguageServerProcess.Start(engine, home, port, csrf, env));

    readonly Func<int, string, ILanguageServerClient> _clientFor =
        clientFor ?? ((port, csrf) => new LanguageServerClient(Http.Value, port, csrf));

    public string Vendor => "antigravity";

    public string CliPath => findEngine()?.BinaryPath ?? "";

    public bool IsAvailable() => findEngine() is not null;

    /// <summary>The app's version: the engine has no version flag, and run with one it starts serving.</summary>
    public string? AdvertisedCliVersion(Func<string, string?> probeCli) => findEngine()?.AppVersion;

    public bool SupportsUnattended => DescribeUnattendedSupport().Supported;

    public bool ReviewFlowRedirectsHome => true;

    /// <summary>The engine keeps its conversations under the agent's home, which a keep-agents shutdown leaves in place
    /// (<see cref="AntigravityAgentHome"/>), so an engine started on it again reopens the cascade.</summary>
    public bool SupportsRestartResume(string? runtimeTransport) => true;

    /// <summary>A resume is judged by the engine loading the cascade, not by a first turn, so an agent that was
    /// waiting comes back waiting.</summary>
    public bool ResumesIdleWithoutPrompt(string? runtimeTransport) => true;

    public void ReleaseResumeState(string agentId) =>
        AntigravityAgentHome.Release(AntigravityHostedAgentRuntimeFactory.ReviewerStateDir(config), agentId, _logger);

    /// <summary>Consent alone: the engine has no build floor, so nothing else withholds the reviewer.</summary>
    public UnattendedSupport DescribeUnattendedSupport() =>
        config.AntigravityUnattendedReviewerEnabled
            ? new(true, null)
            : new(false, AntigravityReviewerCapability.DenialReason(AntigravityReviewerDecision.Disabled, null, null, ""));

    public async Task<IReadOnlyList<VendorModelOption>?> ProbeModelsAsync(CancellationToken ct) {
        if (findEngine() is not { } engine) return null;

        var home = Path.Combine(
            CliModelListProbe.DirectoryFor(AntigravityHostedAgentRuntimeFactory.ReviewerStateDir(config), Vendor), "engine-home");

        if (!ProbesInFlight.TryAdd(home, 0)) return null;

        try {
            return await ProbeInAsync(engine, home, ct).ConfigureAwait(false);
        } finally {
            ProbesInFlight.TryRemove(home, out _);
        }
    }

    async Task<IReadOnlyList<VendorModelOption>?> ProbeInAsync(AntigravityAppEngine engine, string home, CancellationToken ct) {
        ILanguageServerProcess? proc = null;
        using var cap     = new CancellationTokenSource(ProbeDeadline, time);
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct, cap.Token);

        try {
            // The engine writes its credentials and conversations here.
            OwnerOnlyDirectory.Ensure(home);
            OwnerOnlyDirectory.CreateVerified(home);
            foreach (var dir in AntigravityHostedAgentRuntimeFactory.LaunchDirectoriesIn(home, windowsHost: false)) Directory.CreateDirectory(dir);
            if (_macHost && !Path.Exists(Path.Combine(home, "Library", "Keychains")))
                AntigravityHomeKeychain.Apply(config.Home.Path, home, _logger);

            var env = new ProcessStartInfo().Environment;
            AntigravityHostedAgentRuntimeFactory.RedirectUserDirectories(env, home, windowsHost: false);
            env.Remove("GEMINI_CLI_HOME");

            var (port, csrf) = (FreeLoopbackPort(), NewCsrf());
            proc = _startProcess(engine, home, port, csrf, Overlay(env));
            var client = _clientFor(port, csrf);

            await LanguageServerStartup.WaitReadyAsync(proc, engine.AppVersion, client, [], time, ProbeDeadline, limited.Token).ConfigureAwait(false);

            var catalog = await client.GetModelCatalogAsync(limited.Token).ConfigureAwait(false);

            return catalog.Select(m => new VendorModelOption(EngineModelCatalog.SlugFor(m.Label), m.Label)).ToList();
        } catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested)) {
            LogProbeFailed(ex);

            return null;
        } finally {
            if (proc is not null) await StopAsync(proc).ConfigureAwait(false);
        }
    }

    public async Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) {
        if (ctx.IsReview)
            throw new InvalidOperationException(
                "antigravity_pr_review_unsupported: this runtime hosts interactive agents and "
              + "review-flow reviewers only. A PR review needs the `kcap mcp review` tool surface and "
              + "review prompt, which only the PTY launchers build — launch the PR review with Claude.");

        if (ctx.IsReviewFlow && DescribeUnattendedSupport().WithheldReason is { } withheld)
            throw new InvalidOperationException(withheld);

        var engine = findEngine()
         ?? throw new InvalidOperationException(
                "antigravity_app_engine_missing: neither the Antigravity CLI (`agy`) nor the Antigravity app is "
              + "installed on this machine. Install either one and start the agent again.");

        if (ctx.Work != WorkLocation.OwnedWorktree)
            throw new InvalidOperationException(
                "antigravity_reviewer_requires_owned_worktree: this runtime has no containment "
              + "strategy for a borrowed workspace, so it runs only in a daemon-owned worktree.");

        ctx = ctx with { LaunchIdentity = LaunchIdentity.ForLaunch(aliasResultChannel: false) };

        var injected = ctx.IsReviewFlow
            ? AntigravityHostedAgentRuntimeFactory.BuildReviewFlowMcp(ctx)
            : AntigravityHostedKcap.McpServers(ctx);

        // A reviewer without its channel can never report, and a caller's server is what the caller launched for;
        // kcap's own servers are not worth failing a launch over.
        var awaited = ctx.IsReviewFlow ? injected : ctx.McpServers ?? [];

        LogLaunching(ctx.AgentId, ctx.Worktree.Path, ctx.IsReviewFlow, engine.BinaryPath, engine.AppVersion);

        var stateDir = AntigravityHostedAgentRuntimeFactory.ReviewerStateDir(config);
        var resume   = AntigravityHostedAgentRuntimeFactory.IsResume(ctx) ? ctx.ResumeSessionId : null;
        var home = AntigravityHostedAgentRuntimeFactory.CreateLaunchHome(
            config, ctx.AgentId, injected, ctx.IsReviewFlow, resume is not null, _macHost, windowsHost: false, _logger);
        JsonElement? history = null;

        ILanguageServerProcess?   proc    = null;
        AntigravityEngineRuntime? runtime = null;

        try {
            var allowRules = ctx.IsReviewFlow ? AntigravityReviewerPermissions.AllowRulesFor(injected) : [];
            WriteSettings(home, ctx.IsReviewFlow, allowRules);

            var (port, csrf) = (FreeLoopbackPort(), NewCsrf());
            proc = _startProcess(engine, home, port, csrf, EnvironmentFor(config, ctx, home));
            var client = _clientFor(port, csrf);

            await LanguageServerStartup.WaitReadyAsync(
                proc, engine.AppVersion, client, awaited.Select(s => s.Name).ToList(), time,
                TimeSpan.FromSeconds(Math.Max(1, config.AntigravityReviewerLaunchTimeoutSeconds)), ct).ConfigureAwait(false);

            var (modelId, model) = await ResolveModelAsync(proc, client, ctx, engine.AppVersion, ct).ConfigureAwait(false);

            string cascadeId;

            if (resume is not null) {
                history   = await ReopenAsync(proc, client, resume, engine.AppVersion, ct).ConfigureAwait(false);
                cascadeId = resume;
            } else {
                cascadeId = await Call(proc, engine.AppVersion, "StartCascade",
                    t => client.StartCascadeAsync(new Uri(Path.GetFullPath(ctx.Worktree.Path)).AbsoluteUri, t), time, ct).ConfigureAwait(false);
            }

            ctx.Journal?.Open(ctx.Worktree.Path, model);

            var policy = ctx.IsReviewFlow
                ? EnginePermissionPolicy.ForReviewer(allowRules, home, injected.Select(s => s.Name))
                : new EnginePermissionPolicy(true, new HashSet<string>(StringComparer.Ordinal));

            runtime = new AntigravityEngineRuntime(
                proc, client, cascadeId, modelId, model, ctx.Worktree.Path, policy,
                loggers.CreateLogger<AntigravityEngineRuntime>(), time,
                onDisposed: AntigravityHostedAgentRuntimeFactory.HomeDisposal(ctx, home, stateDir, _logger),
                journal: ctx.Journal,
                history: history) {
                // Before the first turn: a clock assigned later stamps nothing for it.
                ActivityClock = ctx.ActivityClock
            };

            if (!string.IsNullOrEmpty(ctx.Prompt)) await runtime.SendUserInputAsync(ctx.Prompt).ConfigureAwait(false);

            return new HostedRuntimeStart(runtime, McpConfigPath: null, Transcript: runtime);
        } catch {
            if (runtime is not null) {
                await runtime.DisposeAsync().ConfigureAwait(false);
            } else if (proc is null || await StopAsync(proc).ConfigureAwait(false)) {
                if (ctx.IsReviewFlow) AntigravityReviewerHome.Delete(home, stateDir, _logger);
                else AntigravityAgentHome.Vacate(home);
            } else {
                // Deleting under an engine that may still be running would leave it writing into an unlinked path.
                LogHomeLeftToSweep(proc.Pid, home);
            }

            // A failed resume keeps the agent's home: the agent is still ledgered, and a later resume or its real end decides.
            if (!ctx.IsReviewFlow && resume is null) ReleaseResumeState(ctx.AgentId);

            throw;
        }
    }

    /// <summary>The trajectory of the cascade a resume continues, once the engine has shown it can load it. A conversation
    /// it cannot find fails the launch, which the orchestrator then continues as a new agent.</summary>
    async Task<JsonElement> ReopenAsync(
            ILanguageServerProcess proc, ILanguageServerClient client, string cascadeId, string appVersion, CancellationToken ct) {
        using var bound  = new CancellationTokenSource(CallBound, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);

        try {
            return await client.GetTrajectoryAsync(cascadeId, linked.Token).ConfigureAwait(false);
        } catch (Exception ex) when (ex is LanguageServerRpcException or HttpRequestException or JsonException
                                        || ex is OperationCanceledException && !ct.IsCancellationRequested) {
            throw new AppEngineLaunchException(
                "antigravity_app_engine_resume_unavailable",
                "The Antigravity app's engine could not reopen the agent's conversation",
                $"App version: {appVersion}; cascade={cascadeId}; {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{proc.LogTail(LogTailBytes)}");
        }
    }

    /// <summary>The requested slug, else the engine's own default, narrowed by the requested effort.</summary>
    async Task<(string ModelId, string Model)> ResolveModelAsync(
            ILanguageServerProcess proc, ILanguageServerClient client, RuntimeStartContext ctx, string appVersion, CancellationToken ct) {
        const string catalogMethod = "GetCascadeModelConfigData";

        var catalog = await Call(proc, appVersion, catalogMethod, client.GetModelCatalogAsync, time, ct).ConfigureAwait(false);
        if (catalog.Count == 0) throw Unsupported(proc, appVersion, catalogMethod, "the model catalog was empty after startup");

        var slug = AntigravityHostedAgentRuntimeFactory.ResolveModel(config, ctx);

        if (string.IsNullOrEmpty(slug)) {
            // An engine with no default of its own runs the first model it offers; one whose default it does not offer is broken.
            var defaultId = await Call(proc, appVersion, catalogMethod, client.GetDefaultModelIdAsync, time, ct).ConfigureAwait(false);
            var label     = defaultId is null
                ? catalog[0].Label
                : catalog.Where(m => m.ModelId == defaultId).Select(m => m.Label).FirstOrDefault()
               ?? throw Unsupported(proc, appVersion, catalogMethod, $"the default model {defaultId} is not in the catalog");
            slug = EngineModelCatalog.SlugFor(label);
        }

        if (EngineModelCatalog.ModelIdFor(catalog, slug, ctx.Effort) is { } modelId)
            return (modelId, EngineModelCatalog.SlugFor(catalog.First(m => m.ModelId == modelId).Label));

        var valid = string.Join(", ", catalog.Select(m => EngineModelCatalog.SlugFor(m.Label)));

        throw new AppEngineLaunchException(
            "antigravity_app_engine_unknown_model",
            $"Antigravity has no model '{slug}'. Choose one of: {valid}",
            $"App version: {appVersion}; requested model: {slug}; effort: {ctx.Effort ?? "none"}; catalog: {valid}");
    }

    /// <summary>An engine that misbehaves after it is ready fails the launch with what support needs, as a startup failure does.</summary>
    static async Task<T> Call<T>(
            ILanguageServerProcess proc, string appVersion, string method, Func<CancellationToken, Task<T>> call, TimeProvider time,
            CancellationToken ct) {
        using var bound  = new CancellationTokenSource(CallBound, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);

        try {
            return await call(linked.Token).ConfigureAwait(false);
        } catch (LanguageServerRpcException ex) {
            throw Unsupported(proc, appVersion, ex.Method, $"status={ex.Status}; body={ex.Body}");
        } catch (Exception ex) when (ex is HttpRequestException or JsonException) {
            throw Unsupported(proc, appVersion, method, $"{ex.GetType().Name}: {ex.Message}");
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            throw Unsupported(proc, appVersion, method, $"no answer within {CallBound.TotalSeconds:F0}s");
        }
    }

    static AppEngineLaunchException Unsupported(ILanguageServerProcess proc, string appVersion, string method, string detail) => new(
        "antigravity_app_engine_unsupported",
        "The Antigravity app's engine failed after it became ready",
        $"App version: {appVersion}; method={method}; {detail}{Environment.NewLine}{proc.LogTail(LogTailBytes)}");

    /// <summary>The engine reads its permission preset from here. A reviewer asks before every action and the runtime
    /// answers from <paramref name="allowRules"/>, so a tool it was not granted is denied rather than run.</summary>
    internal static void WriteSettings(string home, bool reviewFlow, IReadOnlyList<string> allowRules) {
        var path = AntigravityReviewerHome.ResolveInsideHome(
            home, Path.Combine(home, ".gemini", "config", "config.json"), "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using var buffer = new MemoryStream();

        using (var w = new Utf8JsonWriter(buffer)) {
            w.WriteStartObject();
            w.WriteStartObject("userSettings");
            w.WriteBoolean("permissionGrantsV2Migrated", true);
            w.WriteString("permissionPreset", reviewFlow ? RequestReviewPreset : TurboPreset);

            if (reviewFlow) {
                w.WriteStartObject("globalPermissionGrants");
                w.WriteStartArray("allow");
                foreach (var rule in allowRules) w.WriteStringValue(rule);
                w.WriteEndArray();
                w.WriteStartArray("deny");
                w.WriteEndArray();
                w.WriteEndObject();
            }

            w.WriteEndObject();
            w.WriteEndObject();
        }

        File.WriteAllBytes(path, buffer.ToArray());
    }

    /// <summary>The <c>agy</c> turn environment minus its CLI-only switches, as an overlay on the daemon's own.</summary>
    static IDictionary<string, string?> EnvironmentFor(DaemonConfig config, RuntimeStartContext ctx, string home) {
        var env = new ProcessStartInfo().Environment;

        AntigravityHostedAgentRuntimeFactory.RedirectUserDirectories(env, home, windowsHost: false);
        AntigravityHostedKcap.ApplyRoots(env, config, ctx.IsReviewFlow, home);
        env.Remove("GEMINI_CLI_HOME");

        if (!string.IsNullOrEmpty(ctx.ServerUrl)) env[ProfileOverrides.UrlVar] = ctx.ServerUrl;

        env[HostedAgent.AgentIdVar] = ctx.AgentId;
        HostedLaunchMarkers.Apply(env, ctx);
        if (!string.IsNullOrEmpty(ctx.DaemonId))    env["KCAP_DAEMON_ID"]    = ctx.DaemonId;
        if (!string.IsNullOrEmpty(ctx.DaemonEpoch)) env["KCAP_DAEMON_EPOCH"] = ctx.DaemonEpoch;

        return Overlay(env);
    }

    /// <summary>A variable removed from the daemon's environment must reach the child as a removal, not be inherited.</summary>
    static IDictionary<string, string?> Overlay(IDictionary<string, string?> env) {
        var overlay = new Dictionary<string, string?>(env, StringComparer.Ordinal);

        foreach (var key in Environment.GetEnvironmentVariables().Keys.Cast<string>()) overlay.TryAdd(key, null);

        return overlay;
    }

    static int FreeLoopbackPort() {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    static string NewCsrf() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    /// <summary>Whether the engine is confirmed gone, asked before the handle is disposed: a disposed process reads as
    /// exited whether or not it is.</summary>
    async Task<bool> StopAsync(ILanguageServerProcess proc) {
        try {
            await proc.TerminateAsync().ConfigureAwait(false);
        } catch (Exception ex) {
            LogStopFailed(ex, proc.Pid);
        }

        var exited = proc.HasExited;
        await proc.DisposeAsync().ConfigureAwait(false);

        return exited;
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Antigravity engine launch: agentId={AgentId} cwd={Cwd} reviewFlow={ReviewFlow} engine={Engine} appVersion={AppVersion}")]
    partial void LogLaunching(string agentId, string cwd, bool reviewFlow, string engine, string appVersion);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Antigravity engine model probe failed")]
    partial void LogProbeFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Antigravity engine pid {Pid} was not confirmed gone after a failed launch; leaving {Home} for the startup sweep")]
    partial void LogHomeLeftToSweep(int pid, string home);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Antigravity engine pid {Pid} could not be stopped")]
    partial void LogStopFailed(Exception ex, int pid);
}
