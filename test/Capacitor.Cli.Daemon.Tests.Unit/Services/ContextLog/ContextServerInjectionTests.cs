using System.Text.Json;
using System.Text.RegularExpressions;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Harness.Claude;
using Capacitor.Cli.Daemon.Harness.Codex;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Services.ContextLog;
using Capacitor.Cli.Daemon.Tests.Unit.Acp;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Services.ContextLog;

/// Each harness that claims the reserved context server receives it through its own channel, named afresh per launch,
/// with only the bridge file's path in argv, environment and config, and every config outside the worktree.
public partial class ContextServerInjectionTests {
    [TempHome] public required TempHome Home { get; init; }

    const string BridgeUrl = "http://127.0.0.1:47011/ctx-secret-token";
    const string OwnKcap   = "/opt/kcap/bin/kcap";

    string StateDir => Home.CreateDir("state");
    string Worktree => Home.CreateDir("wt");

    ContextServerLaunch NewLaunch() =>
        ContextServerLaunch.For(StateDir, ContextBridgeFiles.Write(StateDir, BridgeUrl), [ContextServerWire.ReadLog]);

    ContextServerLaunch? _launch;
    ContextServerLaunch Launch => _launch ??= NewLaunch();

    RuntimeStartContext Context(string vendor, ContextServerLaunch? server, string? resumeSessionId = null) => new(
        AgentId: "agent-ctx", Vendor: vendor, SourceRepoPath: Worktree,
        Worktree: new WorktreeInfo(Worktree, "wt", Worktree),
        Prompt: null, Model: null, Effort: null, Tools: null,
        IsReview: false, IsReviewFlow: false, Review: null,
        Cols: 120, Rows: 40, ServerUrl: "", DaemonBridgeUrl: null, CapacitorPath: OwnKcap,
        ResumeSessionId: resumeSessionId, ContextServer: server);

    static DaemonConfig Config => new() { ClaudePath = "claude", CodexPath = "codex", CapacitorPath = OwnKcap };

    async Task<(string[] Args, IReadOnlyDictionary<string, string> Env)> BuildPtyLaunch(string vendor, RuntimeStartContext ctx) {
        var harnesses = TestHarnesses.Under(Home);
        IHostedAgentLauncher launcher = vendor == "claude"
            ? new ClaudeLauncher(Config, harnesses, NullLogger<ClaudeLauncher>.Instance) { ReadHelp = static _ => null }
            : new CodexLauncher(Config, harnesses, NullLogger<CodexLauncher>.Instance) { ReadInheritedMcpServers = static _ => [] };
        if (vendor == "codex") CodexHooksWriter.Install(((CodexLauncher) launcher).Paths.UserHooksJson);

        var pty     = new SpyPtyProcessFactory();
        var factory = new PtyHostedAgentRuntimeFactory(launcher, pty, NullLogger<PtyHostedAgentRuntimeFactory>.Instance, TimeProvider.System, Home);
        var start   = await factory.StartAsync(ctx, CancellationToken.None);
        await start.Runtime.DisposeAsync();

        return (pty.LastArgs!, pty.LastEnv!);
    }

    (string[] Args, IReadOnlyDictionary<string, string> Env) BuildCodexAppServerLaunch(RuntimeStartContext ctx) {
        var launcher = new CodexLauncher(Config, TestHarnesses.Under(Home), NullLogger<CodexLauncher>.Instance) { ReadInheritedMcpServers = static _ => [] };
        var launcherCtx = new LauncherContext(ctx.AgentId, ctx.SourceRepoPath, ctx.Worktree, null, null, null, null, false, false, null, null) {
            ContextServer = ctx.ContextServer
        };

        return ([.. launcher.BuildAppServerLaunchArgs(launcherCtx)], CodexHostedAgentRuntimeFactory.BuildEnv(ctx, emitEnvelopeTranscript: true));
    }

    static string ArgAfter(string[] args, string flag) {
        var i = Array.IndexOf(args, flag);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : "";
    }

    [GeneratedRegex("^kcap-context-[0-9a-f]{32}$")]
    private static partial Regex ServerIdShape();

    [Test]
    public async Task No_launch_puts_the_bridge_url_on_argv_or_in_the_environment() {
        foreach (var vendor in new[] { "claude", "codex" }) {
            var (args, env) = await BuildPtyLaunch(vendor, Context(vendor, Launch));
            await Assert.That(string.Join(' ', args)).DoesNotContain(BridgeUrl);
            await Assert.That(env.Values.Any(v => v.Contains(BridgeUrl, StringComparison.Ordinal))).IsFalse();
        }

        var (appArgs, appEnv) = BuildCodexAppServerLaunch(Context("codex", Launch));
        await Assert.That(string.Join(' ', appArgs)).DoesNotContain(BridgeUrl);
        await Assert.That(appEnv.Values.Any(v => v.Contains(BridgeUrl, StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task Configs_live_outside_the_worktree() {
        ContextServerConfigFiles.WriteClaude(Launch, "kcap");

        await Assert.That(File.Exists(Launch.ConfigPath)).IsTrue();
        await Assert.That(CanonicalPath.IsWithin(Launch.ConfigPath, Worktree)).IsFalse();
        await Assert.That(CanonicalPath.IsWithin(Launch.BridgeFile, Worktree)).IsFalse();
    }

    [Test]
    public async Task The_claude_config_names_the_file_not_the_url() {
        var path = ContextServerConfigFiles.WriteClaude(Launch, "/opt/kcap");
        var text = await File.ReadAllTextAsync(path);

        await Assert.That(path).IsEqualTo(Launch.ConfigPath);
        await Assert.That(text).DoesNotContain(BridgeUrl);

        using var doc = JsonDocument.Parse(text);
        var server = doc.RootElement.GetProperty("mcpServers").GetProperty(Launch.ServerId);
        await Assert.That(server.GetProperty("command").GetString()).IsEqualTo("/opt/kcap");
        await Assert.That(server.GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToArray())
            .IsEquivalentTo(["mcp", "context"]);
        var env = server.GetProperty("env");
        await Assert.That(env.GetProperty(ContextServerWire.BridgeFileEnvVar).GetString()).IsEqualTo(Launch.BridgeFile);
        await Assert.That(env.GetProperty(ContextServerWire.ToolsEnvVar).GetString()).IsEqualTo(ContextServerWire.ReadLog);
    }

    [Test, ExcludeOn(OS.Windows)]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task The_claude_config_is_owner_only() {
        var path = ContextServerConfigFiles.WriteClaude(Launch, "kcap");

        await Assert.That(File.GetUnixFileMode(path)).IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Test]
    public async Task Cleanup_deletes_the_claude_config() {
        var path = ContextServerConfigFiles.WriteClaude(Launch, "kcap");

        ContextServerConfigFiles.Delete(Launch);
        ContextServerConfigFiles.Delete(Launch);

        await Assert.That(File.Exists(path)).IsFalse();
    }

    [Test]
    public async Task Claude_allows_exactly_this_launchs_reserved_tools() {
        var (args, _) = await BuildPtyLaunch("claude", Context("claude", Launch));

        await Assert.That(ArgAfter(args, "--mcp-config")).IsEqualTo(Launch.ConfigPath);
        await Assert.That(ArgAfter(args, "--allowedTools")).IsEqualTo($"mcp__{Launch.ServerId}__read_log");
        await Assert.That(string.Join(' ', args)).DoesNotContain("mcp__kcap-context__");
    }

    [Test]
    public async Task Every_launch_gets_a_fresh_server_id() {
        var first  = NewLaunch();
        var second = NewLaunch();

        await Assert.That(first.ServerId).IsNotEqualTo(second.ServerId);
        await Assert.That(Path.GetFileName(first.ConfigPath)).IsEqualTo(first.ServerId + ".json");
        await Assert.That(first.ConfigPath).IsNotEqualTo(second.ConfigPath);
        await Assert.That(ServerIdShape().IsMatch(first.ServerId)).IsTrue();
        await Assert.That(ServerIdShape().IsMatch(second.ServerId)).IsTrue();
    }

    [Test]
    public async Task A_claude_resume_carries_the_server_again() {
        var (args, _) = await BuildPtyLaunch("claude", Context("claude", Launch, resumeSessionId: Guid.NewGuid().ToString()));

        await Assert.That(args).Contains("--resume");
        await Assert.That(ArgAfter(args, "--mcp-config")).IsEqualTo(Launch.ConfigPath);
        await Assert.That(ArgAfter(args, "--allowedTools")).IsEqualTo($"mcp__{Launch.ServerId}__read_log");
    }

    /// <summary>Codex's shell inherits Codex's own environment, so the path reaches the server through the server's own
    /// env table and never through Codex's.</summary>
    [Test]
    public async Task Codex_hands_the_file_path_to_the_server_alone() {
        var serverEnv = $"mcp_servers.{Launch.ServerId}.env={{KCAP_CONTEXT_BRIDGE_FILE=\"{Launch.BridgeFile}\",KCAP_CONTEXT_TOOLS=\"read_log\"}}";

        var (ptyArgs, ptyEnv) = await BuildPtyLaunch("codex", Context("codex", Launch));
        await Assert.That(ptyArgs).Contains(serverEnv);
        await Assert.That(ptyArgs).Contains($"mcp_servers.{Launch.ServerId}.args=[\"mcp\",\"context\"]");
        await Assert.That(ptyEnv.ContainsKey(ContextServerWire.BridgeFileEnvVar)).IsFalse();

        var (appArgs, appEnv) = BuildCodexAppServerLaunch(Context("codex", Launch));
        await Assert.That(appArgs).Contains(serverEnv);
        await Assert.That(appArgs).Contains($"mcp_servers.{Launch.ServerId}.default_tools_approval_mode=\"approve\"");
        await Assert.That(appEnv.ContainsKey(ContextServerWire.BridgeFileEnvVar)).IsFalse();
    }

    /// <summary>PATH may hold an older kcap without <c>mcp context</c>, so every channel names the daemon's own binary.</summary>
    [Test]
    public async Task Every_pty_channel_launches_the_server_from_the_daemons_own_kcap() {
        await BuildPtyLaunch("claude", Context("claude", Launch));
        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Launch.ConfigPath)))
            await Assert.That(doc.RootElement.GetProperty("mcpServers").GetProperty(Launch.ServerId).GetProperty("command").GetString())
                .IsEqualTo(OwnKcap);

        var command = $"mcp_servers.{Launch.ServerId}.command=\"{OwnKcap}\"";
        var (ptyArgs, _) = await BuildPtyLaunch("codex", Context("codex", Launch));
        await Assert.That(ptyArgs).Contains(command);
        var (appArgs, _) = BuildCodexAppServerLaunch(Context("codex", Launch));
        await Assert.That(appArgs).Contains(command);
    }

    [Test]
    public async Task Codex_resume_rebuilds_the_server() {
        var (args, _) = await BuildPtyLaunch("codex", Context("codex", Launch, resumeSessionId: Guid.NewGuid().ToString()));

        await Assert.That(args[0]).IsEqualTo("resume");
        await Assert.That(args).Contains($"mcp_servers.{Launch.ServerId}.enabled=true");
    }

    [Test]
    public async Task Gemini_admits_the_reserved_server_id() {
        var argv = AcpHostedAgentRuntimeFactory.BuildProcessStartInfo(
            AcpVendorDescriptors.Gemini, new DaemonConfig(), Context("gemini", Launch)).ArgumentList.ToArray();

        await Assert.That(ArgAfter(argv, "--allowed-mcp-server-names")).IsEqualTo(Launch.ServerId);
        await Assert.That(argv.Count(a => a == "--allowed-mcp-server-names")).IsEqualTo(1);
    }

    [Test]
    public async Task An_acp_reconnect_resends_the_server() {
        await using var fake = new FakeAcpAgent();
        using var cts = new CancellationTokenSource();
        var loop = fake.RunAsync(cts.Token);

        var factory = new AcpHostedAgentRuntimeFactory(
            descriptor: AcpVendorDescriptors.Cursor,
            config: new DaemonConfig { CursorPath = "cursor-agent" },
            loggerFactory: NullLoggerFactory.Instance,
            connection: new CaptureServerConnection(),
            timeProvider: TimeProvider.System,
            connectionSource: _ => (fake.ClientWriteStream, fake.ClientReadStream, new StubAcpProcess()));

        var started = await factory.StartAsync(Context("cursor", Launch, resumeSessionId: "vendor-session-1"), cts.Token)
            .WaitAsync(WaitHarness.AcpHangGuard);

        var load    = fake.ReceivedCalls.Single(c => c.Method == "session/load").Params!.Value;
        var servers = load.GetProperty("mcpServers").EnumerateArray().ToArray();
        var reserved = servers.Single(s => s.GetProperty("name").GetString() == Launch.ServerId);
        await Assert.That(reserved.GetProperty("command").GetString()).IsEqualTo(OwnKcap);
        await Assert.That(reserved.GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToArray())
            .IsEquivalentTo(["mcp", "context"]);
        await Assert.That(reserved.GetProperty("env").EnumerateArray()
                .Single(e => e.GetProperty("name").GetString() == ContextServerWire.BridgeFileEnvVar)
                .GetProperty("value").GetString())
            .IsEqualTo(Launch.BridgeFile);
        await Assert.That(load.GetRawText()).DoesNotContain(BridgeUrl);

        await cts.CancelAsync();
        try { await loop.WaitAsync(WaitHarness.AcpHangGuard); } catch (OperationCanceledException) { }
        await started.Runtime.DisposeAsync();
    }

    public static IEnumerable<Func<(string Vendor, bool Claims)>> AcpClaims() => [
        () => ("kiro", true),
        () => ("grok", true),
        () => ("gemini", false),
        () => ("cursor", false),
        () => ("opencode", false),
        () => ("mistral-vibe", false),
        () => ("copilot", false),
    ];

    [Test, MethodDataSource(nameof(AcpClaims))]
    public async Task An_acp_vendor_claims_the_reserved_server_only_where_its_frames_name_the_server(string vendor, bool claims) {
        var descriptor = new[] {
            AcpVendorDescriptors.Kiro, AcpVendorDescriptors.Grok, AcpVendorDescriptors.Gemini, AcpVendorDescriptors.Cursor,
            AcpVendorDescriptors.OpenCode, AcpVendorDescriptors.MistralVibe, AcpVendorDescriptors.Copilot,
        }.Single(d => d.Vendor == vendor);
        var factory = new AcpHostedAgentRuntimeFactory(
            descriptor, new DaemonConfig(), NullLoggerFactory.Instance, new CaptureServerConnection(), TimeProvider.System);

        await Assert.That(factory.ContextCapabilities(null).Contains(HostedVendorCapabilities.ReservedServer)).IsEqualTo(claims);
    }

    [Test]
    public async Task Claude_and_codex_claim_the_reserved_server() {
        var harnesses = TestHarnesses.Under(Home);
        var claude = new PtyHostedAgentRuntimeFactory(
            new ClaudeLauncher(Config, harnesses, NullLogger<ClaudeLauncher>.Instance) { ReadHelp = static _ => null }, new SpyPtyProcessFactory(),
            NullLogger<PtyHostedAgentRuntimeFactory>.Instance, TimeProvider.System, Home);
        var codexLauncher = new CodexLauncher(Config, harnesses, NullLogger<CodexLauncher>.Instance);
        var codex = new CodexHostedAgentRuntimeFactory(
            codexLauncher,
            new PtyHostedAgentRuntimeFactory(codexLauncher, new SpyPtyProcessFactory(), NullLogger<PtyHostedAgentRuntimeFactory>.Instance, TimeProvider.System, Home),
            Config, NullLoggerFactory.Instance, TimeProvider.System);

        await Assert.That(claude.ContextCapabilities(null)).Contains(HostedVendorCapabilities.ReservedServer);
        await Assert.That(codex.ContextCapabilities(null)).Contains(HostedVendorCapabilities.ReservedServer);
    }

    /// <summary>Each channel admits the reply tool wherever it admits the read: by exact tool name (Claude, the hook and ACP
    /// arms) or by this launch's server id (Codex, Gemini).</summary>
    [Test]
    public async Task Every_harness_that_admits_read_log_admits_post_reply() {
        var launch = ContextServerLaunch.For(StateDir, ContextBridgeFiles.Write(StateDir, BridgeUrl),
            [ContextServerWire.ReadLog, ContextServerWire.PostReply]);

        var (claude, _) = await BuildPtyLaunch("claude", Context("claude", launch));
        await Assert.That(ArgAfter(claude, "--allowedTools").Split(','))
            .IsEquivalentTo([$"mcp__{launch.ServerId}__read_log", $"mcp__{launch.ServerId}__post_reply"]);

        var tools = $"KCAP_CONTEXT_TOOLS=\"read_log,post_reply\"";
        var (codexPty, _) = await BuildPtyLaunch("codex", Context("codex", launch));
        await Assert.That(codexPty.Any(a => a.StartsWith($"mcp_servers.{launch.ServerId}.env=", StringComparison.Ordinal) && a.Contains(tools))).IsTrue();
        var (codexApp, _) = BuildCodexAppServerLaunch(Context("codex", launch));
        await Assert.That(codexApp).Contains($"mcp_servers.{launch.ServerId}.default_tools_approval_mode=\"approve\"");

        var gemini = AcpHostedAgentRuntimeFactory.BuildProcessStartInfo(
            AcpVendorDescriptors.Gemini, new DaemonConfig(), Context("gemini", launch)).ArgumentList.ToArray();
        await Assert.That(ArgAfter(gemini, "--allowed-mcp-server-names")).IsEqualTo(launch.ServerId);

        foreach (var name in launch.ClaudeToolNames)
            await Assert.That(ContextServerTool.IsReserved(name, launch.ServerId)).IsTrue().Because(name);
    }

    [Test]
    public async Task No_context_tools_means_no_server() {
        foreach (var vendor in new[] { "claude", "codex" }) {
            var (args, env) = await BuildPtyLaunch(vendor, Context(vendor, server: null));
            await Assert.That(string.Join(' ', args)).DoesNotContain(ContextServerWire.ServerIdPrefix);
            await Assert.That(env.ContainsKey(ContextServerWire.BridgeFileEnvVar)).IsFalse();
        }

        await Assert.That(Directory.Exists(Path.Combine(StateDir, "context-mcp"))).IsFalse();
    }
}
