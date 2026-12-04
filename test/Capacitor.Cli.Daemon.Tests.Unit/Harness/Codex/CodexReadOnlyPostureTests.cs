using System.Collections.Concurrent;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Core.GroupChats;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Harness.Codex;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Services.ContextLog;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Codex;

/// A read-only Codex agent runs in the read-only sandbox with approvals off, and reaches no MCP server but its reserved
/// context server: every server its config files would load is disabled, and a launch that cannot list them fails.
public class CodexReadOnlyPostureTests {
    [TempHome] public required TempHome Home { get; init; }

    static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(5);

    const string OwnKcap = "/opt/kcap/bin/kcap";

    DaemonConfig Config => new() { CodexPath = "codex", CapacitorPath = OwnKcap, Home = Home, Binaries = TestBinaries.None };

    string Worktree => Home.CreateDir("wt");

    ContextServerLaunch? _server;
    ContextServerLaunch Server => _server ??= ContextServerLaunch.For(
        Home.CreateDir("state"), ContextBridgeFiles.Write(Home.CreateDir("state"), "http://127.0.0.1:47011/ctx"), [ContextServerWire.ReadLog]);

    CodexLauncher Launcher(
            Func<LauncherContext, IReadOnlyList<InheritedMcpServer>> inventory, string? version = CodexGuestPermissions.ProfileSince,
            ILogger<CodexLauncher>? logger = null) =>
        new(Config, TestHarnesses.Under(Home), logger ?? NullLogger<CodexLauncher>.Instance) {
            ReadInheritedMcpServers = inventory, ResolveCodexVersion = _ => version,
        };

    sealed class CapturingLogger : ILogger<CodexLauncher> {
        public readonly ConcurrentQueue<(LogLevel Level, string Message)> Entries = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception)));
    }

    /// <summary>A guest on a Codex too old for the profile keeps the legacy read-only sandbox, which reads the whole disk;
    /// the operator is told so, and a confined guest raises nothing.</summary>
    [Test]
    [Arguments(false, "0.172.0", true)]
    [Arguments(true, "0.172.0", true)]
    [Arguments(false, CodexGuestPermissions.ProfileSince, false)]
    [Arguments(true, CodexGuestPermissions.ProfileSince, false)]
    public async Task A_guest_left_on_the_legacy_sandbox_is_warned_what_it_can_read(bool appServer, string version, bool warned) {
        var logger = new CapturingLogger();

        Build(Launcher(_ => [], version, logger), Ctx(AgentPostures.ReadOnly), appServer);

        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("whole disk", StringComparison.Ordinal));
        await Assert.That(warnings.Any()).IsEqualTo(warned);
    }

    LauncherContext Ctx(string posture) => new(
        AgentId: "guest-1", SourceRepoPath: Worktree, Worktree: new WorktreeInfo(Worktree, "wt", Worktree),
        Prompt: "q", Model: null, Effort: null, Tools: null, IsReview: false, IsReviewFlow: false, Review: null, ReviewLaunch: null) {
        Work = WorkLocation.Shared, ContextServer = Server, Posture = posture,
    };

    /// <summary>As the factory does for the app-server: the profile is chosen once and handed to the args builder.</summary>
    static string[] Build(CodexLauncher launcher, LauncherContext ctx, bool appServer) =>
        appServer
            ? [.. launcher.BuildAppServerLaunchArgs(ctx with { CodexGuestProfile = ctx.CodexGuestProfile ?? launcher.GuestProfileFor(ctx) })]
            : launcher.BuildArgs(ctx).Args;

    static string? DisableTable(string[] args) => args.FirstOrDefault(a => a.StartsWith("mcp_servers={", StringComparison.Ordinal));

    static bool Disables(string[] args, string name) =>
        DisableTable(args) is { } table && table.Contains($"\"{name}\"={{enabled=false", StringComparison.Ordinal);

    [Test]
    [Arguments(WorkLocation.InPlace, null)]
    [Arguments(WorkLocation.Shared, null)]
    [Arguments(WorkLocation.OwnedWorktree, "workspace-write")]
    public async Task A_read_only_agent_resolves_to_the_read_only_sandbox(WorkLocation work, string? callerSandbox) {
        var caller = callerSandbox is null ? null : new CodexLaunchPosture(callerSandbox, "on-request");

        await Assert.That(CodexPosturePolicy.Resolve(work, false, caller, AgentPostures.ReadOnly)).IsEqualTo(("read-only", "never"));
    }

    /// <summary>A read-only guest's approvals are off by design and it is confined, so the warning that an agent's posture
    /// takes away the bridge's prompts or reaches outside its worktree is not raised for it; it still is for a write
    /// agent that chose either.</summary>
    [Test]
    [Arguments(AgentPostures.ReadOnly, "read-only", "never", false)]
    [Arguments(AgentPostures.Write, "read-only", "never", true)]
    [Arguments(AgentPostures.Write, "workspace-write", "never", true)]
    [Arguments(AgentPostures.Write, "danger-full-access", "on-request", true)]
    [Arguments(AgentPostures.Write, "workspace-write", "on-request", false)]
    public async Task Only_a_write_agent_is_warned_for_a_posture_that_defeats_the_bridge(
            string posture, string sandbox, string approval, bool warned) =>
        await Assert.That(CodexPosturePolicy.DefeatsTheBridge((sandbox, approval), posture)).IsEqualTo(warned);

    [Test]
    public async Task A_read_only_launch_refuses_a_codex_launch_posture() {
        var cmd = new LaunchAgentCommand("a", "p", "default", null, "/repo", null, null, "codex",
            CodexPosture: new("workspace-write", "on-request"), Posture: AgentPostures.ReadOnly);

        await Assert.That(CodexPosturePolicy.RejectionReason(cmd)).StartsWith("codex_posture_conflict:");
    }

    /// The daemon's own resume and continue fallback rebuild the pair it recorded for a read-only agent; only a different
    /// pair conflicts.
    [Test]
    [Arguments("sess-1", null, true)]
    [Arguments(null, null, true)]
    [Arguments("sess-1", "auto_review", false)]
    public async Task A_read_only_launch_takes_back_its_own_recorded_pair(string? resumeSessionId, string? reviewer, bool accepted) {
        var cmd = new LaunchAgentCommand("a", "p", "default", null, "/repo", null, null, "codex",
            CodexPosture: new("read-only", "never", reviewer), Posture: AgentPostures.ReadOnly, ResumeSessionId: resumeSessionId);

        await Assert.That(CodexPosturePolicy.RejectionReason(cmd) is null).IsEqualTo(accepted);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_read_only_launch_disables_every_other_mcp_server(bool appServer) {
        LauncherContext? listedFor = null;
        var launcher = Launcher(ctx => { listedFor = ctx; return [new("kcap-flows"), new("repo")]; });

        var args = Build(launcher, Ctx(AgentPostures.ReadOnly), appServer);

        await Assert.That(listedFor!.Worktree.Path).IsEqualTo(Worktree);
        await Assert.That(Disables(args, "kcap-flows")).IsTrue();
        await Assert.That(Disables(args, "repo")).IsTrue();
        await Assert.That(args).Contains($"mcp_servers.{Server.ServerId}.enabled=true");
        await Assert.That(args).Contains("apps");
    }

    /// The terminal UI serves its own task tools, create_worktree among them, as a server the config files never name.
    [Test]
    public async Task A_pty_read_only_launch_disables_the_terminal_ui_tools() {
        var args = Build(Launcher(_ => []), Ctx(AgentPostures.ReadOnly), appServer: false);

        await Assert.That(Disables(args, "codex_tui")).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_reserved_server_survives_the_isolation(bool appServer) {
        var launcher = Launcher(_ => [new(Server.ServerId), new("kcap-plans")]);

        var args = Build(launcher, Ctx(AgentPostures.ReadOnly), appServer);

        await Assert.That(Disables(args, Server.ServerId)).IsFalse();
        await Assert.That(args).Contains($"mcp_servers.{Server.ServerId}.enabled=true");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_unreadable_codex_config_fails_the_read_only_launch_coded(bool appServer) {
        var launcher = Launcher(_ => throw new CodexReviewerMcpIsolationException("'codex mcp list --json' exited 1: unclosed table"));

        var ex = await Assert.That(() => Build(launcher, Ctx(AgentPostures.ReadOnly), appServer))
            .Throws<CodexReviewerMcpIsolationException>();

        await Assert.That(ex!.Message).StartsWith("read_only_unenforced: mcp config unreadable");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_write_launch_keeps_its_ambient_servers(bool appServer) {
        var listed = false;
        var launcher = Launcher(_ => { listed = true; return [new("kcap-plans")]; });

        var args = Build(launcher, Ctx(AgentPostures.Write), appServer);

        await Assert.That(listed).IsFalse();
        await Assert.That(DisableTable(args)).IsNull();
        await Assert.That(args.Any(a => a.StartsWith("default_permissions=", StringComparison.Ordinal))).IsFalse();
        await Assert.That(args).DoesNotContain("web_search=\"disabled\"");
    }

    static string? Profile(string[] args) =>
        args.FirstOrDefault(a => a.StartsWith("default_permissions=", StringComparison.Ordinal)) is { } arg
            ? arg["default_permissions=".Length..].Trim('"')
            : null;

    static string? Filesystem(string[] args) =>
        Profile(args) is { } profile ? args.FirstOrDefault(a => a.StartsWith($"permissions.{profile}.filesystem=", StringComparison.Ordinal)) : null;

    static readonly string[] EnvRestrictions = [
        "web_search=\"disabled\"", "shell_environment_policy.inherit=\"core\"", "shell_environment_policy.ignore_default_excludes=false",
        "shell_environment_policy.experimental_use_profile=false",
        // A shell snapshot replays the owner's login-shell functions and aliases into the guest's commands.
        "features.shell_snapshot=false", "features.shell_snapshot_v2=false",
    ];

    /// <summary>A trusted worktree's `.codex/config.toml` merges into any profile it can name, so a guest's profile is new
    /// per launch, and its network and workspace roots are stated rather than left to a merge.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_guests_profile_is_new_per_launch_and_states_its_network_and_roots(bool appServer) {
        var launcher = Launcher(_ => []);

        var first  = Build(launcher, Ctx(AgentPostures.ReadOnly), appServer);
        var second = Build(launcher, Ctx(AgentPostures.ReadOnly), appServer);

        var profile = Profile(first)!;
        await Assert.That(profile).StartsWith("kcap-guest-");
        await Assert.That(Profile(second)).IsNotEqualTo(profile);
        await Assert.That(first).Contains($"permissions.{profile}.network.enabled=false");
        await Assert.That(first).Contains($"permissions.{profile}.workspace_roots={{}}");
    }

    /// <summary>A name pattern misses secrets such as `DATABASE_URL`, `GITHUB_PAT` or a `*_DSN`, so a guest's shell starts
    /// from Codex's core variables (PATH, HOME, USER, LANG, …) and gets only the named extras the daemon has, as literal
    /// values. No config layer can widen it: filters only remove, `inherit` is set here, and no shell profile is sourced.
    /// On every Codex, with web search off.</summary>
    [Test, NotInParallel]
    [Arguments(false, CodexGuestPermissions.ProfileSince)]
    [Arguments(true, CodexGuestPermissions.ProfileSince)]
    [Arguments(false, "0.172.0")]
    [Arguments(true, "0.172.0")]
    public async Task A_guests_shell_sees_no_secrets_and_no_web(bool appServer, string version) {
        using var database = EnvScope.Exclusive("DATABASE_URL", "postgres://app:pw@db/x");
        using var pat      = EnvScope.Exclusive("GITHUB_PAT", "pat-value");
        using var dsn      = EnvScope.Exclusive("SENTRY_DSN", "https://key@sentry/1");
        using var term     = EnvScope.Exclusive("TERM", "xterm-256color");

        var args = Build(Launcher(_ => [], version), Ctx(AgentPostures.ReadOnly), appServer);

        foreach (var arg in EnvRestrictions) await Assert.That(args).Contains(arg);
        await Assert.That(args.Single(a => a.StartsWith("shell_environment_policy.set=", StringComparison.Ordinal)))
            .Contains("TERM=\"xterm-256color\"");
        await Assert.That(args.Any(a => a.Contains("DATABASE_URL") || a.Contains("GITHUB_PAT") || a.Contains("SENTRY_DSN"))).IsFalse();
    }

    /// <summary>The app-server's args name the profile the factory chose, so they and the thread requests always agree;
    /// the builder never decides again.</summary>
    [Test]
    public async Task The_app_server_args_name_the_profile_they_are_given() {
        var launcher = Launcher(_ => [], version: "0.172.0");
        var ctx      = Ctx(AgentPostures.ReadOnly);

        var given    = launcher.BuildAppServerLaunchArgs(ctx with { CodexGuestProfile = "kcap-guest-given" }).ToArray();
        var withheld = launcher.BuildAppServerLaunchArgs(ctx).ToArray();

        await Assert.That(Profile(given)).IsEqualTo("kcap-guest-given");
        await Assert.That(Profile(withheld)).IsNull();
    }

    /// <summary>A wrapper that is in no installed package grants nothing beyond its own directory: the package walk stops at
    /// `node_modules` and never reaches, say, a `package.json` in the home.</summary>
    [Test]
    public async Task A_javascript_codex_outside_node_modules_grants_no_ancestor() {
        File.WriteAllText(Home.PathTo("package.json"), "{}");
        var tools = Home.CreateDir("tools", "bin");
        File.WriteAllText(Path.Join(tools, "codex.js"), "");

        var dirs = CodexGuestPermissions.ExecutableDirectories(Path.Join(tools, "codex.js"));

        await Assert.That(dirs).IsEquivalentTo(new[] { (string)tools });
    }

    /// <summary>pnpm keeps each package, the platform package included, in its own `.pnpm` store directory, so the store
    /// stays readable.</summary>
    [Test]
    public async Task A_pnpm_installed_codex_keeps_its_store_readable() {
        Skip.When(OperatingSystem.IsWindows(), "symlinks need privileges on Windows");
        var store   = Home.CreateDir("pnpm", "global", "5", "node_modules", ".pnpm");
        var wrapper = Home.CreateDir("pnpm", "global", "5", "node_modules", ".pnpm", "@openai+codex@0.173.0", "node_modules", "@openai", "codex", "bin");
        File.WriteAllText(Path.Join(Path.GetDirectoryName(wrapper)!, "package.json"), "{}");
        File.WriteAllText(Path.Join(wrapper, "codex.js"), "");
        var bin = Home.CreateDir("pnpm", "bin");
        File.CreateSymbolicLink(Path.Join(bin, "codex"), Path.Join(wrapper, "codex.js"));

        var dirs = CodexGuestPermissions.ExecutableDirectories(Path.Join(bin, "codex"));

        await Assert.That(dirs).Contains((string)store);
    }

    /// <summary>A Codex older than the verified profile, or one whose version cannot be read, keeps the legacy read-only
    /// sandbox: a guest never runs with neither.</summary>
    [Test]
    [Arguments("0.172.0")]
    [Arguments(null)]
    public async Task A_codex_too_old_for_the_profile_keeps_the_read_only_sandbox(string? version) {
        var launcher = Launcher(_ => [], version);
        var ctx      = Ctx(AgentPostures.ReadOnly);

        var args = Build(launcher, ctx, appServer: false);

        await Assert.That(ArgAfter(args, "--sandbox")).IsEqualTo("read-only");
        await Assert.That(Profile(args)).IsNull();
        await Assert.That(launcher.GuestProfileFor(ctx)).IsNull();
    }

    /// <summary>A review flow keeps its own isolation and the legacy read-only sandbox even when read-only, never neither.</summary>
    [Test]
    public async Task A_read_only_review_flow_keeps_the_read_only_sandbox() {
        var launcher = Launcher(_ => []);
        var ctx      = Ctx(AgentPostures.ReadOnly) with { IsReviewFlow = true };

        var args = Build(launcher, ctx, appServer: false);

        await Assert.That(ArgAfter(args, "--sandbox")).IsEqualTo("read-only");
        await Assert.That(Profile(args)).IsNull();
        await Assert.That(launcher.GuestProfileFor(ctx)).IsNull();
    }

    /// <summary>An npm install's link chain ends at its JavaScript wrapper, which starts the native binary from a platform
    /// package beside it; the whole package scope stays readable.</summary>
    [Test]
    public async Task An_npm_installed_codex_keeps_its_native_package_readable() {
        Skip.When(OperatingSystem.IsWindows(), "symlinks need privileges on Windows");
        var scope = Home.CreateDir(".nvm", "versions", "node", "v22", "lib", "node_modules", "@openai");
        var wrapper = Home.CreateDir(".nvm", "versions", "node", "v22", "lib", "node_modules", "@openai", "codex", "bin");
        File.WriteAllText(Path.Join(Path.GetDirectoryName(wrapper)!, "package.json"), "{}");
        File.WriteAllText(Path.Join(wrapper, "codex.js"), "");
        Home.CreateDir(".nvm", "versions", "node", "v22", "lib", "node_modules", "@openai", "codex-darwin-arm64", "vendor");
        var bin = Home.CreateDir(".nvm", "versions", "node", "v22", "bin");
        File.CreateSymbolicLink(Path.Join(bin, "codex"), Path.Join("..", "lib", "node_modules", "@openai", "codex", "bin", "codex.js"));

        var dirs = CodexGuestPermissions.ExecutableDirectories(Path.Join(bin, "codex"));

        await Assert.That(dirs).Contains((string)scope);
    }

    /// <summary>Codex's read-only sandbox reads the whole disk and its web search opens any URL, so what a guest reads could
    /// leave in one. A guest runs under its own permissions profile: the disk outside the home, the worktree and the
    /// attachments it is given, and no web search.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_read_only_launch_reads_only_outside_the_home_and_in_its_own_tree(bool appServer) {
        var attachments = Home.CreateDir("store", "attachments");

        var args = Build(Launcher(_ => []), Ctx(AgentPostures.ReadOnly) with { AttachmentsDirectory = attachments }, appServer);

        await Assert.That(Profile(args)).StartsWith("kcap-guest-");
        var filesystem = Filesystem(args)!;
        await Assert.That(filesystem).Contains("\":root\"=\"read\"");
        await Assert.That(filesystem).Contains($"\"{Home.Path}\"=\"deny\"");
        await Assert.That(filesystem).Contains("\":project_roots\"=\"read\"");
        await Assert.That(filesystem).Contains($"\"{(string)attachments}\"=\"read\"");
    }

    /// <summary>Codex re-executes its own binary inside the sandbox, so each directory on the launch path's symlink chain
    /// stays readable even when the home is not.</summary>
    [Test]
    public async Task Every_directory_on_the_codex_symlink_chain_is_readable() {
        Skip.When(OperatingSystem.IsWindows(), "symlinks need privileges on Windows");
        var release = Home.CreateDir("pkg", "releases", "1.0", "bin");
        File.WriteAllText(Path.Join(release, "codex"), "");
        Directory.CreateSymbolicLink(Home.PathTo("pkg", "current"), Path.Join("releases", "1.0"));
        var bin = Home.CreateDir("bin");
        File.CreateSymbolicLink(Path.Join(bin, "codex"), Home.PathTo("pkg", "current", "bin", "codex"));

        var dirs = CodexGuestPermissions.ExecutableDirectories(Path.Join(bin, "codex"));

        await Assert.That(dirs).IsEquivalentTo(new[] { (string)bin, Home.PathTo("pkg"), (string)release }, CollectionOrdering.Matching);
    }

    /// <summary>A linked worktree keeps its history in the main repository's git directory, which stays readable.</summary>
    [Test]
    public async Task A_linked_worktrees_git_store_is_readable() {
        var common = Home.CreateDir("repo", ".git");
        var gitDir = Home.CreateDir("repo", ".git", "worktrees", "wt");
        File.WriteAllText(Path.Join(gitDir, "commondir"), "../..\n");
        var tree = Home.CreateDir("trees", "wt");
        File.WriteAllText(Path.Join(tree, ".git"), $"gitdir: {(string)gitDir}\n");

        await Assert.That(CodexGuestPermissions.GitCommonDirectory(tree)).IsEqualTo((string)common);
        await Assert.That(CodexGuestPermissions.GitCommonDirectory(Home.CreateDir("plain"))).IsNull();
    }

    /// <summary>A legacy sandbox replaces the permissions profile, so a guest's terminal launch passes none.</summary>
    [Test]
    public async Task A_pty_read_only_launch_is_confined_by_its_profile_not_the_legacy_sandbox() {
        var launcher = Launcher(_ => []);
        CodexHooksWriter.Install(launcher.Paths.UserHooksJson);
        var pty     = new SpyPtyProcessFactory();
        var factory = new PtyHostedAgentRuntimeFactory(launcher, pty, NullLogger<PtyHostedAgentRuntimeFactory>.Instance, TimeProvider.System, Home);

        var start = await factory.StartAsync(StartCtx(AgentPostures.ReadOnly), CancellationToken.None);
        var outcome = await start.Runtime.SetPostureAsync(AgentPostures.Write, CancellationToken.None);
        await start.Runtime.DisposeAsync();

        await Assert.That(pty.LastArgs!).DoesNotContain("--sandbox");
        await Assert.That(Profile(pty.LastArgs!)).StartsWith("kcap-guest-");
        await Assert.That(ArgAfter(pty.LastArgs!, "--ask-for-approval")).IsEqualTo("never");
        await Assert.That(launcher.DisablesApprovalPrompts(Ctx(AgentPostures.ReadOnly))).IsTrue();
        await Assert.That(outcome).IsEqualTo(AgentPostureOutcomes.RelaunchRequired);
    }

    /// The thread's MCP servers are fixed when it starts, so neither direction can change without a relaunch: read-only
    /// needs the ambient servers gone, and write needs them back. A read-only thread sends no legacy sandbox, which
    /// would replace its permissions profile.
    [Test]
    [NotInParallel]
    [Arguments(AgentPostures.ReadOnly, AgentPostures.Write, null, null, "never")]
    [Arguments(AgentPostures.Write, AgentPostures.ReadOnly, "workspace-write", "workspaceWrite", "on-request")]
    public async Task An_app_server_posture_change_needs_a_relaunch(
            string launched, string target, string? threadSandbox, string? sandboxType, string approval) {
        var launcher = Launcher(_ => [new("kcap-plans")]);
        CodexHooksWriter.Install(launcher.Paths.UserHooksJson);
        await using var fake = new FakeCodexAppServer();
        using var codexEnv = EnvScope.Exclusive("CODEX_HOME", Home.PathTo(".codex"));
        IReadOnlyList<string>? spawnedWith = null;
        CodexAppServerSpawnFactory seam = (_, args, _, _, _, _, _, _) => {
            spawnedWith = args;
            return Task.FromResult<(CodexAppServerConnection, IAcpProcess)>((fake.ConnectClient(), new FakeProcess()));
        };
        var config = new DaemonConfig { CodexPath = "codex", CapacitorPath = OwnKcap, Version = "0.146.0", Home = Home, Binaries = TestBinaries.None };
        var resolution = CodexTransportResolution.Resolve(1, true, () => "0.146.0");
        config.CodexResolution = config.AcknowledgedCodexResolution = resolution;
        var factory = new CodexHostedAgentRuntimeFactory(launcher, new SpyPtyFactory(), config, NullLoggerFactory.Instance,
            TimeProvider.System, seam, installedVersion: () => "0.146.0");

        var start   = await factory.StartAsync(StartCtx(launched) with { Prompt = "q" }, CancellationToken.None).WaitAsync(HangGuard);
        await ((CodexAppServerHostedAgentRuntime) start.Runtime).BeginFirstTurnAsync().WaitAsync(HangGuard);
        var outcome = await start.Runtime.SetPostureAsync(target, CancellationToken.None);
        await start.Runtime.DisposeAsync();

        await Assert.That(outcome).IsEqualTo(AgentPostureOutcomes.RelaunchRequired);
        await Assert.That(fake.LastThreadStartSandbox).IsEqualTo(threadSandbox);
        await Assert.That(fake.LastThreadProfile).IsEqualTo(launched == AgentPostures.ReadOnly ? Profile([.. spawnedWith!]) : null);
        await Assert.That(fake.LastTurnSandboxType).IsEqualTo(sandboxType);
        await Assert.That(fake.LastTurnApprovalPolicy).IsEqualTo(approval);
        await Assert.That(spawnedWith!.Any(a => a.StartsWith("mcp_servers={", StringComparison.Ordinal)))
            .IsEqualTo(launched == AgentPostures.ReadOnly);
    }

    RuntimeStartContext StartCtx(string posture) => new(
        AgentId: "guest-1", Vendor: "codex", SourceRepoPath: Worktree, Worktree: new WorktreeInfo(Worktree, "wt", Worktree),
        Prompt: null, Model: null, Effort: null, Tools: null, IsReview: false, IsReviewFlow: false, Review: null,
        Cols: 120, Rows: 40, ServerUrl: "", DaemonBridgeUrl: null, CapacitorPath: OwnKcap,
        Work: WorkLocation.Shared, ContextServer: Server, Posture: posture);

    static string ArgAfter(string[] args, string flag) {
        var i = Array.IndexOf(args, flag);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : "";
    }

    sealed class FakeProcess : IAcpProcess {
        public int  Pid       => 7;
        public bool HasExited { get; private set; }
        public int? ExitCode  => HasExited ? 0 : null;
        public Task WaitForExitAsync(TimeSpan? timeout = null) => Task.CompletedTask;
        public Task TerminateAsync(TimeSpan? timeout = null) { HasExited = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { HasExited = true; return ValueTask.CompletedTask; }
    }

    sealed class SpyPtyFactory : IHostedAgentRuntimeFactory {
        public string Vendor  => "codex";
        public string CliPath => "codex";
        public bool IsAvailable() => true;
        public bool SupportsUnattended => true;
        public Task<HostedRuntimeStart> StartAsync(RuntimeStartContext ctx, CancellationToken ct) =>
            throw new InvalidOperationException("the app-server route was expected");
    }
}
