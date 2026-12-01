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
    internal static readonly TimeSpan StartupDeadline = TimeSpan.FromSeconds(60);

    const string TurboPreset         = "AGENT_PERMISSION_PRESET_TURBO";
    const string RequestReviewPreset = "AGENT_PERMISSION_PRESET_REQUEST_REVIEW";

    // One loopback client for the daemon's life; a proxy would see the engine's CSRF token.
    static readonly Lazy<HttpClient> Http = new(() => new HttpClient(new SocketsHttpHandler { UseProxy = false }));

    readonly ILogger _logger  = loggers.CreateLogger<AntigravityEngineRuntimeFactory>();
    readonly bool    _macHost = macHost ?? OperatingSystem.IsMacOS();

    readonly Func<AntigravityAppEngine, string, int, string, IDictionary<string, string?>, ILanguageServerProcess> _startProcess =
        startProcess ?? ((engine, home, port, csrf, env) => LanguageServerProcess.Start(engine, home, port, csrf, env));

    readonly Func<int, string, ILanguageServerClient> _clientFor =
        clientFor ?? ((port, csrf) => new LanguageServerClient(Http.Value, port, csrf));

    public string Vendor => "antigravity";

    public string CliPath => findEngine()?.BinaryPath ?? "";

    public bool IsAvailable() => findEngine() is not null;

    public bool SupportsUnattended => DescribeUnattendedSupport().Supported;

    public bool ReviewFlowRedirectsHome => true;

    public bool SupportsRestartResume(string? runtimeTransport) => true;

    /// <summary>Consent alone: the engine has no build floor, so nothing else withholds the reviewer.</summary>
    public UnattendedSupport DescribeUnattendedSupport() =>
        config.AntigravityUnattendedReviewerEnabled
            ? new(true, null)
            : new(false, AntigravityReviewerCapability.DenialReason(AntigravityReviewerDecision.Disabled, null, null, ""));

    public async Task<IReadOnlyList<VendorModelOption>?> ProbeModelsAsync(CancellationToken ct) {
        if (findEngine() is not { } engine) return null;

        var home = Path.Combine(
            CliModelListProbe.DirectoryFor(AntigravityHostedAgentRuntimeFactory.ReviewerStateDir(config), Vendor), "engine-home");

        foreach (var dir in AntigravityHostedAgentRuntimeFactory.LaunchDirectoriesIn(home, windowsHost: false)) Directory.CreateDirectory(dir);
        if (_macHost && !Path.Exists(Path.Combine(home, "Library", "Keychains")))
            AntigravityHomeKeychain.Apply(config.Home.Path, home, _logger);

        var env = new ProcessStartInfo().Environment;
        AntigravityHostedAgentRuntimeFactory.RedirectUserDirectories(env, home, windowsHost: false);
        env.Remove("GEMINI_CLI_HOME");

        var (port, csrf) = (FreeLoopbackPort(), NewCsrf());
        ILanguageServerProcess? proc = null;

        try {
            proc = _startProcess(engine, home, port, csrf, Overlay(env));
            var client = _clientFor(port, csrf);

            await LanguageServerStartup.WaitReadyAsync(proc, engine.AppVersion, client, [], time, StartupDeadline, ct).ConfigureAwait(false);

            var catalog = await client.GetModelCatalogAsync(ct).ConfigureAwait(false);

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
            : ctx.McpServers ?? [];

        LogLaunching(ctx.AgentId, ctx.Worktree.Path, ctx.IsReviewFlow, engine.BinaryPath, engine.AppVersion);

        var stateDir = AntigravityHostedAgentRuntimeFactory.ReviewerStateDir(config);
        var home = AntigravityHostedAgentRuntimeFactory.CreateLaunchHome(
            config, ctx.AgentId, injected, ctx.IsReviewFlow, _macHost, windowsHost: false, _logger);

        ILanguageServerProcess?   proc    = null;
        AntigravityEngineRuntime? runtime = null;

        try {
            var allowRules = ctx.IsReviewFlow ? AntigravityReviewerPermissions.AllowRulesFor(injected) : [];
            WriteSettings(home, ctx.IsReviewFlow, allowRules);

            var (port, csrf) = (FreeLoopbackPort(), NewCsrf());
            proc = _startProcess(engine, home, port, csrf, EnvironmentFor(ctx, home));
            var client = _clientFor(port, csrf);

            await LanguageServerStartup.WaitReadyAsync(
                proc, engine.AppVersion, client, injected.Select(s => s.Name).ToList(), time, StartupDeadline, ct).ConfigureAwait(false);

            var (modelId, model) = await ResolveModelAsync(client, ctx, engine.AppVersion, ct).ConfigureAwait(false);

            var cascadeId = !string.IsNullOrEmpty(ctx.ResumeSessionId)
                ? ctx.ResumeSessionId
                : await client.StartCascadeAsync(new Uri(ctx.Worktree.Path).AbsoluteUri, ct).ConfigureAwait(false);

            ctx.Journal?.Open(ctx.Worktree.Path, model);

            var policy = new EnginePermissionPolicy(!ctx.IsReviewFlow, allowRules.ToHashSet(StringComparer.Ordinal));

            runtime = new AntigravityEngineRuntime(
                proc, client, cascadeId, modelId, model, ctx.Worktree.Path, policy,
                loggers.CreateLogger<AntigravityEngineRuntime>(), time,
                onDisposed: () => AntigravityReviewerHome.Delete(home, stateDir, _logger),
                journal: ctx.Journal) {
                // Before the first turn: a clock assigned later stamps nothing for it.
                ActivityClock = ctx.ActivityClock
            };

            if (!string.IsNullOrEmpty(ctx.Prompt)) await runtime.SendUserInputAsync(ctx.Prompt).ConfigureAwait(false);

            return new HostedRuntimeStart(runtime, McpConfigPath: null, Transcript: runtime);
        } catch {
            if (runtime is not null) {
                await runtime.DisposeAsync().ConfigureAwait(false);
            } else {
                if (proc is not null) await StopAsync(proc).ConfigureAwait(false);
                AntigravityReviewerHome.Delete(home, stateDir, _logger);
            }

            throw;
        }
    }

    /// <summary>The requested slug, else the engine's own default, narrowed by the requested effort.</summary>
    async Task<(string ModelId, string Model)> ResolveModelAsync(
            ILanguageServerClient client, RuntimeStartContext ctx, string appVersion, CancellationToken ct) {
        var catalog = await client.GetModelCatalogAsync(ct).ConfigureAwait(false);
        var slug    = AntigravityHostedAgentRuntimeFactory.ResolveModel(config, ctx);

        if (string.IsNullOrEmpty(slug)) {
            var defaultId = await client.GetDefaultModelIdAsync(ct).ConfigureAwait(false);
            var label     = catalog.Where(m => m.ModelId == defaultId).Select(m => m.Label).FirstOrDefault() ?? catalog[0].Label;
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
    static IDictionary<string, string?> EnvironmentFor(RuntimeStartContext ctx, string home) {
        var env = new ProcessStartInfo().Environment;

        AntigravityHostedAgentRuntimeFactory.RedirectUserDirectories(env, home, windowsHost: false);
        env[ConfigRoot.ConfigDirEnvVar] = ConfigRoot.UnderHome(home).Directory;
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

    async Task StopAsync(ILanguageServerProcess proc) {
        try {
            await proc.TerminateAsync().ConfigureAwait(false);
        } catch (Exception ex) {
            LogStopFailed(ex, proc.Pid);
        }

        await proc.DisposeAsync().ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Antigravity engine launch: agentId={AgentId} cwd={Cwd} reviewFlow={ReviewFlow} engine={Engine} appVersion={AppVersion}")]
    partial void LogLaunching(string agentId, string cwd, bool reviewFlow, string engine, string appVersion);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Antigravity engine model probe failed")]
    partial void LogProbeFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Antigravity engine pid {Pid} could not be stopped")]
    partial void LogStopFailed(Exception ex, int pid);
}
