using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Commands;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Core.GroupChats;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Mcp;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Services.ContextLog;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Harness.Codex;

internal sealed partial class CodexLauncher(
        DaemonConfig           config,
        HarnessRegistry        harnesses,
        ILogger<CodexLauncher> logger
    ) : IHostedAgentLauncher {
    internal CodexPaths Paths => harnesses.Of<CodexHarness>().Paths;

    internal CodexPaths PathsFor(ResolvedAccount? account) =>
        account is null ? Paths : AccountLayouts.Codex(config.Home, account.Directory);

    public string Vendor  => "codex";
    public string CliPath => harnesses.LaunchCommand(HarnessId.Codex, config.CodexPath);
    public bool   SupportsUnattended => true;
    public bool   SupportsPrReview   => true;
    public bool   SupportsResume     => true;
    public bool   SupportsBorrowedReviewFlow => true;

    // Only `never` guarantees no dialog an Enter could accept, which is what gates the PTY submit strategy: a read-only
    // agent, a borrowed reviewer or a caller-selected `never`. A PR review always asks (BuildReviewArgs), whatever
    // Resolve says.
    public bool DisablesApprovalPrompts(LauncherContext ctx) =>
        !ctx.IsReview
     && string.Equals(CodexPosturePolicy.Resolve(ctx.Work, ctx.IsReviewFlow, ctx.CodexPosture, ctx.Posture).Approval, "never", StringComparison.Ordinal);
    public string BorrowedReviewContainment => "native-tool-clamp";

    /// <summary>Codex owns its own reviewer-model policy (known OpenAI/Codex slug families →
    /// slug-level equivalence key). Stateless singleton.</summary>
    public IReviewerModelResolver? ReviewerModelResolver => CodexReviewerModelResolver.Instance;

    // Codex supports its Windows sandbox on Windows 10 1809 (build 17763) and newer only;
    // Windows 11 is the recommended baseline. Older builds lack the APIs its restricted-token
    // and ACL boundaries rely on, so the CLI is unusable there even when installed.
    // https://developers.openai.com/codex/windows
    const int MinWindowsBuild = 17763;

    internal const string UnsupportedWindowsMessage =
        "Hosted Codex agents need Windows 10 1809 (build 17763) or newer — Windows 11 recommended. " +
        "Codex's Windows sandbox is unavailable on this host. "                                      +
        "See https://developers.openai.com/codex/windows";

    /// <summary>Non-Windows is always supported — the macOS/Linux path predates this gate.</summary>
    internal static bool WindowsVersionSupported =>
        !OperatingSystem.IsWindows() || OperatingSystem.IsWindowsVersionAtLeast(10, 0, MinWindowsBuild);

    // Version gate BEFORE the PATH probe, so an unsupported host never advertises the vendor at
    // all — the launch dialog hides Codex rather than offering a launch that cannot work.
    public bool IsAvailable() => WindowsVersionSupported && config.Binaries.Finds(CliPath);

    public IReadOnlyList<string> ContextCapabilities(string? cliVersion) => [HostedVendorCapabilities.ReservedServer];

    /// <summary>
    /// The MCP servers a launch would load: <c>codex mcp list --json</c>
    /// (<see cref="CodexMcpInventory.ListInheritedServers"/>) run in the launch's directory under its account's
    /// <c>CODEX_HOME</c>, so the user config, the project's <c>.codex/config.toml</c> and native plugins are all
    /// counted. Injectable so <see cref="BuildArgs"/> stays deterministic in unit tests. Throwing is fail-closed: the
    /// launch is rejected rather than started with servers it could not see.
    /// </summary>
    internal Func<LauncherContext, IReadOnlyList<InheritedMcpServer>> ReadInheritedMcpServers { get; init; } =
        ctx => ListLaunchServers(config, harnesses, ctx);

    /// <summary>The version of the Codex binary at a path, or null when it cannot be read. The resolver bounds a hung
    /// binary; <see cref="CodexVersion"/> keeps its answer per build.</summary>
    internal Func<string, string?> ResolveCodexVersion { get; init; } = path => {
        try {
            return new VendorVersionResolver(config.Binaries).Resolve(path, allowPrerelease: true);
        } catch (InvalidOperationException) {
            return null;
        }
    };

    readonly Lock _versionLock = new();
    (string Path, DateTime? WrittenAt, string? Version)? _version;

    /// <summary>The launched Codex's version, probed once per binary path and modification time, so a launch probes at
    /// most once and an upgraded or swapped Codex is probed again.</summary>
    string? CodexVersion() {
        var path = CliPath;
        var writtenAt = ModifiedAt(path);
        lock (_versionLock) {
            if (_version is { } known && known.Path == path && known.WrittenAt == writtenAt) return known.Version;
        }

        var version = ResolveCodexVersion(path);
        lock (_versionLock) _version = (path, writtenAt, version);
        return version;
    }

    DateTime? ModifiedAt(string path) {
        try {
            var resolved = Path.IsPathRooted(path) ? path : config.Binaries.Resolve(path);
            return resolved is not null && File.Exists(resolved) ? File.GetLastWriteTimeUtc(resolved) : null;
        } catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    static IReadOnlyList<InheritedMcpServer> ListLaunchServers(DaemonConfig config, HarnessRegistry harnesses, LauncherContext ctx) {
        var overlay = new Dictionary<string, string>(StringComparer.Ordinal);
        var remove  = ctx.Account is { } account ? VendorHomeEnv.Apply(overlay, "codex", account, config.Home) : [];

        return CodexMcpInventory.ListInheritedServers(
            harnesses.LaunchCommand(HarnessId.Codex, config.CodexPath), ctx.Worktree.Path, overlay, remove);
    }

    /// <summary>Inert <c>command</c> stamped on a disabled TRANSPORT-LESS server's override. Codex
    /// requires a transport to be present to accept an <c>mcp_servers.&lt;name&gt;</c> override — a
    /// plugin-provided server has no transport at the config layer, so <c>enabled=false</c> alone
    /// fails config load with "invalid transport" (verified against 0.144.3). Supplying this sentinel
    /// satisfies the validator; it is never executed because the server is disabled, and Codex does
    /// not check that the command exists for a disabled server, so the value is cross-platform safe.
    /// NEVER stamped on a url-based server: <c>-c</c> deep-merges over <c>config.toml</c>, so a
    /// config-defined url server would end up with BOTH <c>url</c> and <c>command</c> and fail config
    /// load with "url is not supported for stdio" (verified against 0.144.6) — those
    /// re-state their own <c>url</c> instead.</summary>
    internal const string DisabledServerSentinelCommand = "kcap-review-flow-isolation-disabled";

    /// <summary>The server the terminal UI registers for its own task tools. <c>codex mcp list</c> never reports it,
    /// and its <c>create_worktree</c> runs under <c>never</c> in the read-only sandbox.</summary>
    internal const string TerminalUiServer = "codex_tui";

    static readonly string[] CriticalHookEvents = ["SessionStart", "Stop", "PermissionRequest"];

    public void Prepare(LauncherContext ctx) {
        // Step 0: refuse an unsupported Windows build before touching the worktree. IsAvailable
        // normally keeps us off this path entirely; this catches an in-flight or stale-vendor-list
        // launch and turns it into an actionable LaunchFailed instead of a spawn error.
        if (!WindowsVersionSupported) throw new CodexUnsupportedWindowsException(UnsupportedWindowsMessage);

        // A directory this launch did not create (a borrowed cwd, an in-place session, a shared tree)
        // skips the overlay. A shared tree is still trusted, since an untrusted one opens on a trust prompt no
        // hosted launch can answer. Trust entries are never removed.
        var owned = ctx.Work == WorkLocation.OwnedWorktree;
        var paths = PathsFor(ctx.Account);

        if (owned) {
            // Step 1: overlay source/.codex into worktree FIRST so project-scope
            // hooks (kcap plugin install --codex --project) become visible to
            // the preflight in step 2. Best-effort.
            try {
                var sourceCodexDir = Path.Combine(ctx.SourceRepoPath, ".codex");

                if (Directory.Exists(sourceCodexDir)) {
                    FileSystemOverlay.OverlayDirectory(sourceCodexDir, Path.Combine(ctx.Worktree.Path, ".codex"));

                    // The overlay copies the SOURCE's whole .codex in, which re-materialises
                    // `.codex/config.toml` after worktree creation deliberately removed it — undoing the
                    // containment for every Codex launch. It matters where the source checkout is itself
                    // the untrusted branch: a borrowed snapshot (source is the user's cwd) or `--worktree`
                    // from a checkout already on that branch.
                    //
                    // Re-running the neutralizer is preferred over teaching the overlay an exclusion list:
                    // it reuses the one canonical path list, and the overlay's actual purpose is
                    // `.codex/hooks.json` (project-scope hooks; MCP servers are registered in the
                    // user-scope config.toml), so nothing this launcher needs is lost.
                    WorktreeManager.NeutralizeWorkspaceMcpConfig(ctx.Worktree.Path);
                }
            } catch (Exception ex) {
                LogOverlayFailed(ex, ctx.AgentId);
            }
        }

        // Step 2: hook preflight (fail-fast, read-only). Either worktree/cwd-scope OR the launch
        // account's user scope is sufficient. Runs for borrowed cwd too — it only reads.
        var worktreeHooks = Path.Combine(ctx.Worktree.Path, ".codex", "hooks.json");

        if (!HooksInstalledIn(worktreeHooks) && !HooksInstalledIn(paths.UserHooksJson)) {
            // Not `kcap plugin install --codex`: it wires the CLI shell's Codex directory, which
            // need not be the one this launch uses.
            throw new CodexHooksNotInstalledException(
                $"Codex hooks not installed in {paths.Home}. Run `kcap accounts add codex {ShellArgument.Quote(paths.Home)}` " +
                "to wire that directory, or `kcap plugin install --codex --project` "                   +
                "(project scope), and try again."
            );
        }

        if (owned || ctx.Work == WorkLocation.Shared) {
            // Step 3: pre-trust the worktree in the launch account's config.toml. Best-effort.
            try {
                CodexConfigWriter.TrustWorktree(ctx.Worktree.Path, paths, logger);
            } catch (Exception ex) {
                LogTrustFailed(ex, ctx.AgentId);
            }
        }

        if (ctx.Tools is { Length: > 0 }) {
            LogToolsIgnoredForCodex(ctx.AgentId, ctx.Tools.Length);
        }
    }

    public LaunchArgs BuildArgs(LauncherContext ctx) {
        // Re-assert the orchestrator's guard for every non-interactive shape, BEFORE the PR-review
        // branch returns — a posture here means that guard was bypassed, and each of these launches
        // owes its posture to a containment rule: a borrowed cwd is the user's real checkout, a
        // review-flow reviewer has no human to answer a prompt, and PR review is fixed by contract.
        if (ctx.CodexPosture is not null
         && (ctx.IsReview || ctx.IsReviewFlow || ctx.Work == WorkLocation.BorrowedCwd)) {
            throw new InvalidOperationException(
                "codex_posture_not_overridable: a launch posture reached a borrowed, review-flow or PR-review launch");
        }

        if (ctx is { IsReview: true, ReviewLaunch: { } launch }) {
            return BuildReviewArgs(ctx, launch);
        }

        // Selected pair for an interactive owned-worktree launch; otherwise the derived containment
        // values — borrowed cwd is read-only (read-only is proven in the headless runner, including
        // with MCP injection, so the flow-result tool still works).
        var (sandbox, approval) = CodexPosturePolicy.Resolve(ctx.Work, ctx.IsReviewFlow, ctx.CodexPosture, ctx.Posture);

        var args = new List<string>();

        // `codex resume` accepts every flag below, so the subcommand and id simply lead. Rollout
        // discovery records the id dashless, and Codex resumes only the dashed form.
        if (ctx.ResumeSessionId is { } resumeId) {
            args.Add("resume");
            args.Add(Guid.TryParse(resumeId, out var resumeGuid) ? resumeGuid.ToString("D") : resumeId);
        }

        // A guest's profile is replaced by any legacy sandbox; without one it keeps the legacy read-only sandbox.
        var profile = GuestProfileFor(ctx);
        args.AddRange(["--cd", ctx.Worktree.Path]);
        if (profile is null) args.AddRange(["--sandbox", sandbox]);
        args.AddRange(["--ask-for-approval", approval]);

        AddReviewerArg(args, ctx);
        SkipUpdateCheck(args);

        // codex 0.146+ parks the interactive session on a "Hooks need review" prompt for any hook
        // it hasn't persisted trust for. A hosted launch has no one to answer it, so it hangs at
        // "Waiting for session to start". kcap installs and owns these hooks (it vets the source),
        // so bypass the per-invocation trust gate — same posture as the sandbox/approval flags
        // above. Global flag, so it also covers unattended review-flow reviewers.
        args.Add("--dangerously-bypass-hook-trust");

        // Review-flow reviewers get exactly ONE MCP server: kcap-flow-result (+ any
        // allowlisted, non-flow-starting server) — it can only submit a result, never start a
        // flow. Codex's `-c` overrides deep-merge into the layout's config.toml (no analog of
        // Claude's `--strict-mcp-config`), so we (1) DISABLE every inherited server — from
        // config.toml AND native plugins, enumerated via `codex mcp list --json` — in one
        // `-c mcp_servers={ … }` table override that handles dotted/plugin names too, then
        // (2) force-enable exactly the whitelisted names with `enabled=true`. Otherwise a
        // reviewer inherits every user MCP server (including a hand-registered kcap-flows with
        // start_review_flow, vanishing the recursion guard), or — if the user's own config
        // already disabled a whitelisted name — starts without its result-submission channel.
        // Fail-closed: if the inherited set can't be enumerated, DisableInheritedMcpServers
        // throws and the launch is rejected rather than proceeding with nothing disabled.
        if (ctx.IsReviewFlow) {
            args.AddRange(["--disable", "apps"]);
            AppendMcpIsolationArgs(args, ctx, appServer: false);
        } else if (IsReadOnly(ctx)) {
            args.AddRange(["--disable", "apps"]);
            DisableAmbientMcpServers(args, ctx, [TerminalUiServer]);
            args.AddRange(GuestPermissions(ctx, profile));
            if (profile is null) LogGuestOnLegacySandbox(ctx.AgentId, CodexVersion() ?? "unknown");
        }

        AddContextServer(args, ctx, appServer: false);

        if (!ctx.IsReviewFlow && !IsReadOnly(ctx)) ForwardSessionLookupToConfiguredServers(args, ctx);

        AddModelArg(args, ctx);

        var effort = ctx.Effort;

        if (!string.IsNullOrEmpty(effort) && !string.Equals(effort, "auto", StringComparison.OrdinalIgnoreCase)) {
            var mapped = string.Equals(effort, "max", StringComparison.OrdinalIgnoreCase) ? "xhigh" : effort;
            args.Add("-c");
            args.Add($"model_reasoning_effort=\"{mapped}\"");
        }

        args.Add("--no-alt-screen");

        if (!string.IsNullOrEmpty(ctx.Prompt)) {
            args.Add("--");
            args.Add(ctx.Prompt);
        }

        return new([.. args], McpConfigPath: null);
    }

    /// <summary>The shared MCP-isolation pass used by both transports: disable every inherited
    /// server, force-enable the flow-result server, materialize the allowlist. <paramref name="appServer"/>
    /// additionally stamps <c>default_tools_approval_mode="approve"</c> on each whitelisted server —
    /// required only for the <c>codex app-server</c> transport, where the first tool call otherwise
    /// raises an approval that wedges the turn even under <c>approvalPolicy: never</c> (the PTY TUI
    /// does not). Emitting them here (rather than duplicating the isolation in the app-server builder)
    /// keeps the two transports' overrides byte-identical apart from that one arm.</summary>
    void AppendMcpIsolationArgs(List<string> args, LauncherContext ctx, bool appServer) {
        DisableInheritedMcpServers(args, ctx, appServer ? [] : [TerminalUiServer]);
        AddFlowResultServer(args, ctx, appServer);
        AddAllowlistServers(args, ctx, appServer);
    }

    /// <summary>Builds the argv passed to <c>codex app-server</c> (the tokens after the
    /// <c>app-server</c> subcommand) for a hosted review-flow reviewer: <c>--disable apps</c> — the
    /// <c>codex_apps</c> ChatGPT-connector runtime is not an <c>mcp_servers</c> entry and bypasses the
    /// disable table, so it must be turned off explicitly — plus the shared MCP-isolation <c>-c</c>
    /// overrides (with the per-whitelisted-server approval-mode arm). Sandbox, approval, model and
    /// effort are per-turn protocol parameters on the app-server transport, not argv, so none appear
    /// here.</summary>
    public IReadOnlyList<string> BuildAppServerLaunchArgs(LauncherContext ctx) {
        var args = new List<string> { "--disable", "apps" };
        SkipUpdateCheck(args);

        if (ctx.IsReviewFlow) AppendMcpIsolationArgs(args, ctx, appServer: true);
        else if (IsReadOnly(ctx)) {
            DisableAmbientMcpServers(args, ctx, []);
            // The factory chose the profile, which the thread requests name too; deciding again could disagree.
            args.AddRange(GuestPermissions(ctx, ctx.CodexGuestProfile));
            if (ctx.CodexGuestProfile is null) LogGuestOnLegacySandbox(ctx.AgentId, CodexVersion() ?? "unknown");
        }

        AddContextServer(args, ctx, appServer: true);

        if (!ctx.IsReviewFlow && !IsReadOnly(ctx)) ForwardSessionLookupToConfiguredServers(args, ctx);

        return args;
    }

    static bool IsReadOnly(LauncherContext ctx) => ctx.Posture == AgentPostures.ReadOnly;

    /// <summary>The permissions profile a read-only launch runs under, or null when the installed Codex is not known to
    /// honour one. A review flow keeps its own isolation and the legacy sandbox.</summary>
    internal string? GuestProfileFor(LauncherContext ctx) =>
        IsReadOnly(ctx) && !ctx.IsReviewFlow && TakesGuestProfile() ? ctx.CodexGuestProfile ?? CodexGuestPermissions.NewProfile() : null;

    bool TakesGuestProfile() =>
        CodexVersion() is { } version && PrereleaseSemver.Compare(version, CodexGuestPermissions.ProfileSince) >= 0;

    IReadOnlyList<string> GuestPermissions(LauncherContext ctx, string? profile) =>
        profile is null
            ? CodexGuestPermissions.Restrictions(Environment.GetEnvironmentVariable)
            : CodexGuestPermissions.Args(
                profile, config.Home.Path, ctx.Worktree.Path,
                config.Binaries.Resolve(CliPath) ?? (Path.IsPathRooted(CliPath) ? CliPath : null),
                ctx.AttachmentsDirectory, Environment.GetEnvironmentVariable);

    /// <summary>Codex runs MCP tools outside its sandbox, so a read-only agent may reach only its reserved server: every
    /// other server the launch would load is disabled, plus <paramref name="unlisted"/>, which the listing cannot
    /// report. A listing that fails fails the launch.</summary>
    void DisableAmbientMcpServers(List<string> args, LauncherContext ctx, string[] unlisted) {
        IReadOnlyList<InheritedMcpServer> servers;
        try {
            servers = ReadInheritedMcpServers(ctx);
        } catch (CodexReviewerMcpIsolationException ex) {
            throw new CodexReviewerMcpIsolationException($"read_only_unenforced: mcp config unreadable: {ex.Message}");
        }

        HashSet<string> reserved = ctx.ContextServer is { } server ? [server.ServerId] : [];
        AppendDisableTable(args, [.. servers, .. unlisted.Select(name => new InheritedMcpServer(name))], reserved);
    }

    /// <summary>
    /// Disables every MCP server a reviewer would inherit, from <c>config.toml</c> and native plugins
    /// (<see cref="ReadInheritedMcpServers"/>), plus <paramref name="unlisted"/>, which the listing cannot report, so
    /// only the whitelisted ones load. All disables go in one
    /// <c>-c mcp_servers={…}</c> value:
    /// <list type="bullet">
    ///   <item>a dotted server name mis-splits as a <c>-c</c> key but targets exactly as a quoted key in the
    ///     value;</item>
    ///   <item>a plugin server has no config-layer transport, so a bare <c>enabled=false</c> fails config
    ///     load; it gets the inert <see cref="DisabledServerSentinelCommand"/>, while a URL server restates
    ///     its <c>url</c>, since <c>url</c> plus <c>command</c> also fails;</item>
    ///   <item>separate <c>-c mcp_servers</c> overrides do not accumulate (last wins).</item>
    /// </list>
    /// Fails closed: if the inherited set cannot be enumerated, the launch is rejected.
    /// </summary>
    void DisableInheritedMcpServers(List<string> args, LauncherContext ctx, string[] unlisted) =>
        AppendDisableTable(args, [.. ReadInheritedMcpServers(ctx), .. unlisted.Select(name => new InheritedMcpServer(name))],
            WhitelistedServerNames(ctx));

    static void AppendDisableTable(List<string> args, IReadOnlyList<InheritedMcpServer> servers, HashSet<string> whitelisted) {
        var entries = new List<string>();

        foreach (var server in servers) {
            if (string.IsNullOrEmpty(server.Name)) continue;
            if (whitelisted.Contains(server.Name)) continue;

            // TomlString both quotes and escapes, so ANY name — dotted, quoted, or containing
            // control chars — becomes a valid inline-table key that Codex resolves to exactly one
            // server. A url server keeps its own transport (deep-merging the sentinel command onto
            // it would fail config load); the sentinel transport makes plugin-provided
            // (transport-less) servers disable-able too.
            entries.Add(server.Url is { Length: > 0 } url
                ? $"{TomlString(server.Name)}={{enabled=false,url={TomlString(url)}}}"
                : $"{TomlString(server.Name)}={{enabled=false,command={TomlString(DisabledServerSentinelCommand)},args=[]}}");
        }

        if (entries.Count == 0) return;

        args.Add("-c");
        args.Add($"mcp_servers={{{string.Join(",", entries)}}}");
    }

    /// <summary>The MCP server names <see cref="AddFlowResultServer"/> +
    /// <see cref="AddAllowlistServers"/> will enable — the disable pass must never disable one of
    /// these. Empty when the daemon has no server URL / kcap path (nothing is whitelisted, so the
    /// disable pass strips everything — the recursion-safe default).</summary>
    HashSet<string> WhitelistedServerNames(LauncherContext ctx) {
        var set = new HashSet<string>(StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(config.ServerUrl) || string.IsNullOrWhiteSpace(config.CapacitorPath)) return set;

        set.Add("kcap-flow-result");

        foreach (var name in ctx.McpAllowlist ?? []) {
            var descriptor = KcapMcpRegistry.Resolve(name);

            if (descriptor is null || descriptor.StartsFlows) continue;

            set.Add(descriptor.Id);
        }

        return set;
    }

    /// <summary>Registers the reviewer-side result-submission server. Skipped (zero
    /// servers — the recursion-safe default) when the daemon has no server URL or kcap path;
    /// the reviewer then falls back to the transcript marker per the prompt contract.</summary>
    void AddFlowResultServer(List<string> args, LauncherContext ctx, bool appServer) {
        if (string.IsNullOrWhiteSpace(config.ServerUrl) || string.IsNullOrWhiteSpace(config.CapacitorPath)) return;

        const string name = "kcap-flow-result";

        // Force-enable: the disable pass above skips this name, but the user's OWN
        // config.toml may already have it (or never had it) set to enabled=false from
        // a prior manual registration. `-c` deep-merges over that file, so skipping the disable
        // is not enough on its own — an explicit enabled=true override wins regardless.
        args.Add("-c");
        args.Add($"mcp_servers.{name}.enabled=true");
        args.Add("-c");
        args.Add($"mcp_servers.{name}.command={TomlString(config.CapacitorPath)}");
        args.Add("-c");
        args.Add($"mcp_servers.{name}.args=[{TomlString("mcp")},{TomlString("flow-result")}]");
        args.Add("-c");
        args.Add($"mcp_servers.{name}.env={{{ProfileOverrides.UrlVar}={TomlString(config.ServerUrl)},KCAP_FLOW_AGENT_ID={TomlString(ctx.AgentId)}}}");
        args.Add("-c");
        args.Add($"mcp_servers.{name}.tool_timeout_sec={(long)KcapMcpRegistry.ReservedResultChannelToolTimeout.TotalSeconds}");
        AddAppServerApprovalMode(args, name, appServer);
    }

    /// <summary>Materializes the flow definition's <see cref="LauncherContext.McpAllowlist"/> as dotted overrides.
    /// Each name resolves against the kcap-owned <see cref="KcapMcpRegistry"/>, never user config; unknown names are
    /// skipped and a flow-starting server is stripped whatever the listing (the recursion guard). These servers never
    /// get KCAP_FLOW_AGENT_ID, which only the result channel carries. Skipped when the daemon has no server URL or
    /// kcap path.</summary>
    void AddAllowlistServers(List<string> args, LauncherContext ctx, bool appServer) {
        if (string.IsNullOrWhiteSpace(config.ServerUrl) || string.IsNullOrWhiteSpace(config.CapacitorPath)) return;

        var envVars = new Lazy<bool>(TakesEnvVars);

        foreach (var name in ctx.McpAllowlist ?? []) {
            var descriptor = KcapMcpRegistry.Resolve(name);

            if (descriptor is null) {
                // name may be null here — a wire-deserialized allowlist element — so log it
                // defensively rather than let a null flow into the formatter unlabeled.
                LogAllowlistEntryUnknown(name ?? "(null)", ctx.AgentId);
                continue;
            }

            if (descriptor.StartsFlows) {
                LogAllowlistEntryStripped(name, ctx.AgentId);
                continue;
            }

            var id       = descriptor.Id;
            var argsList = string.Join(",", descriptor.Args.Select(TomlString));

            // Force-enable for the same reason as AddFlowResultServer: the user's own config
            // may already carry this name disabled, and `-c` only deep-merges over it.
            args.Add("-c");
            args.Add($"mcp_servers.{id}.enabled=true");
            args.Add("-c");
            args.Add($"mcp_servers.{id}.command={TomlString(config.CapacitorPath)}");
            args.Add("-c");
            args.Add($"mcp_servers.{id}.args=[{argsList}]");
            args.Add("-c");
            args.Add($"mcp_servers.{id}.env={{{ProfileOverrides.UrlVar}={TomlString(config.ServerUrl)}}}");
            if (envVars.Value) {
                args.Add("-c");
                args.Add($"mcp_servers.{id}.{SessionLookupEnvVars}");
            }
            AddAppServerApprovalMode(args, id, appServer);
        }
    }

    /// <summary>Codex starts an MCP server with a minimal environment plus the variables its entry names, so a kcap
    /// server finds its hosted agent's session only through these. An unset one is skipped, which leaves a private
    /// agent's servers unbound.</summary>
    static readonly string SessionLookupEnvVars =
        $"env_vars=[{string.Join(",", new[] {
            HostedAgent.DaemonAgentIdVar, DaemonNameResolver.NameVar, DaemonStore.DaemonsDirEnvVar, ConfigRoot.ConfigDirEnvVar,
        }.Select(TomlString))}]";

    /// <summary>The Codex release that added <c>mcp_servers.&lt;name&gt;.env_vars</c>; an older one fails the launch on the key.
    /// A prerelease orders below its release, so a 0.47.0 prerelease is not trusted with it.</summary>
    internal const string EnvVarsSince = "0.47.0";

    /// <summary>Whether the installed Codex is known to take <c>env_vars</c>; an unreadable version is not.</summary>
    bool TakesEnvVars() {
        var version = CodexVersion();
        if (version is not null && PrereleaseSemver.Compare(version, EnvVarsSince) >= 0) return true;

        LogSessionLookupWithheld(version ?? "unknown");
        return false;
    }

    /// <summary>Only for the kcap servers the config defines: Codex rejects an override of a server with no transport.</summary>
    void ForwardSessionLookupToConfiguredServers(List<string> args, LauncherContext ctx) {
        var defined = CodexConfigToml.ReadMcpServerNames(PathsFor(ctx.Account).ConfigToml).ToHashSet(StringComparer.Ordinal);
        var envVars = new Lazy<bool>(TakesEnvVars);

        foreach (var server in KcapMcpServers.ForCodex) {
            if (!defined.Contains(server.Name) || !envVars.Value) continue;

            args.Add("-c");
            args.Add($"mcp_servers.{server.Name}.{SessionLookupEnvVars}");
        }
    }

    /// <summary>The reserved context server. Its environment goes in the server's own env table, never in Codex's:
    /// Codex's shell tool inherits Codex's environment. The path is no secret; the URL stays in the file.</summary>
    void AddContextServer(List<string> args, LauncherContext ctx, bool appServer) {
        if (ctx.ContextServer is not { } server) return;

        var id = server.ServerId;
        args.Add("-c");
        args.Add($"mcp_servers.{id}.enabled=true");
        args.Add("-c");
        args.Add($"mcp_servers.{id}.command={TomlString(config.CapacitorPath)}");
        args.Add("-c");
        args.Add($"mcp_servers.{id}.args=[{string.Join(",", ContextServerLaunch.Args.Select(TomlString))}]");
        args.Add("-c");
        args.Add($"mcp_servers.{id}.env={{{string.Join(",", server.Environment.Select(e => $"{e.Key}={TomlString(e.Value)}"))}}}");
        AddAppServerApprovalMode(args, id, appServer);
    }

    /// <summary>On the app-server transport only, pre-approve a whitelisted server's tools:
    /// <c>codex app-server</c> raises an approval on the FIRST tool call of an untrusted MCP server
    /// even under <c>approvalPolicy: never</c>, which would wedge an unattended reviewer's turn.
    /// <c>default_tools_approval_mode="approve"</c> suppresses it (<c>trust_level</c> does not).
    /// A no-op for the PTY transport.</summary>
    static void AddAppServerApprovalMode(List<string> args, string serverId, bool appServer) {
        if (!appServer) return;

        args.Add("-c");
        args.Add($"mcp_servers.{serverId}.default_tools_approval_mode=\"approve\"");
    }

    /// True when <paramref name="model"/> is a concrete model slug to pass through to Codex, rather than
    /// empty or the "default" no-override sentinel. "default" is the sentinel from the flow/agent
    /// dispatch; passing it to Codex verbatim — as PTY `-m default`, or as the app-server
    /// thread/turn `model` param — is rejected on a ChatGPT account ("The 'default' model is not
    /// supported when using Codex with a ChatGPT account") and yields a failed/empty turn. Omitting it
    /// makes Codex resolve the model from its config.toml (mirrors the effort=="auto" case). Shared
    /// by the PTY launch args AND <c>CodexAppServerHostedAgentRuntime</c>'s thread/turn params so the
    /// sentinel is honored on every Codex transport.
    internal static bool IsConcreteModel(string? model) =>
        !string.IsNullOrEmpty(model) && !string.Equals(model, "default", StringComparison.OrdinalIgnoreCase);

    /// Append `-m &lt;model&gt;` unless the model is empty or the "default" no-override sentinel
    /// (see <see cref="IsConcreteModel"/>).
    void AddModelArg(List<string> args, LauncherContext ctx) {
        if (!IsConcreteModel(ctx.Model)) return;

        args.Add("-m");
        // A reviewer's model is pinned and priced by the server, which validates the slug it sent and
        // not whatever this host's config would swap it for — a round that reviewed under a
        // substituted model would carry an authority it does not have. A reviewer that parks on the
        // migration dialog instead is reaped by its first-output deadline, which is the visible
        // failure this trade prefers.
        args.Add(ctx.IsReviewFlow || ctx.IsReview ? ctx.Model! : MigratedModel(ctx.Model!, ctx));
    }

    /// <summary>The slug Codex would end up on anyway, when its own
    /// <c>[notice.model_migrations]</c> maps the one asked for. Passing the retired slug instead
    /// raises a modal migration dialog before <c>thread/start</c>: nothing correlates the session
    /// while it is up, a parked TUI still renders so no stuck-launch watchdog fires, and the user sits
    /// on "Waiting for session to start…" until something answers it. Read from the operator's own
    /// acknowledged map, never a table of ours — Codex owns which model replaces which, and an
    /// unacknowledged migration is not in there to read.</summary>
    string MigratedModel(string model, LauncherContext ctx) {
        var migrations = CodexConfigToml.ReadModelMigrations(PathsFor(ctx.Account).ConfigToml);

        if (!migrations.TryGetValue(model, out var migrated)
         || string.IsNullOrWhiteSpace(migrated)
         || string.Equals(migrated, model, StringComparison.Ordinal))
            return model;

        LogModelMigrated(ctx.AgentId, model, migrated);

        return migrated;
    }

    /// Review launch: inject the same kcap-review MCP server Claude gets, but via
    /// ephemeral `-c` overrides (no config.toml mutation, nothing to clean
    /// up), and pass the rendered review prompt as Codex's initial prompt (Codex has
    /// no --system-prompt equivalent).
    ///
    /// The posture is FIXED here, Codex auto-review deciding each request: a posture supplied with
    /// this launch kind is rejected upstream by CodexPosturePolicy rather than reaching this method.
    LaunchArgs BuildReviewArgs(LauncherContext ctx, ReviewLaunchBuilder.ReviewLaunch launch) {
        const string serverName = ReviewLaunchBuilder.McpServerName;
        var          mcp        = launch.Mcp;

        var args = new List<string> {
            "--cd",
            ctx.Worktree.Path,
            "--sandbox",
            "workspace-write",
            "--ask-for-approval",
            "on-request"
        };

        AddReviewerArg(args, ctx);
        SkipUpdateCheck(args);

        var argsList = string.Join(",", mcp.Args.Select(TomlString));
        var envList  = string.Join(",", mcp.Env.Select(kv => $"{kv.Key}={TomlString(kv.Value)}"));

        args.Add("-c");
        args.Add($"mcp_servers.{serverName}.command={TomlString(mcp.Command)}");
        args.Add("-c");
        args.Add($"mcp_servers.{serverName}.args=[{argsList}]");
        args.Add("-c");
        args.Add($"mcp_servers.{serverName}.env={{{envList}}}");

        AddModelArg(args, ctx);

        args.Add("--no-alt-screen");
        args.Add("--");
        args.Add(launch.SystemPrompt);

        return new([.. args], McpConfigPath: null);
    }

    /// Encode a value as a TOML basic string: wrap in double quotes and escape
    /// backslashes, double quotes, and control characters. TOML basic strings forbid
    /// raw control chars, so an unescaped tab/newline/CR would yield invalid TOML and
    /// fail the Codex `-c` config parse. Covers Windows paths and arbitrary URLs.
    // Shared with the codex app-server argv builder so the two transports encode -c overrides
    // identically; the implementation lives in CodexToml.
    static string TomlString(string value) => CodexToml.Quote(value);

    /// <summary>Codex's startup update prompt defaults to "Update now", so the first Enter a hosted agent receives runs
    /// Codex's installer and the agent exits. Codex reads the key from 0.64 on; an older Codex ignores an unknown config key.</summary>
    static void SkipUpdateCheck(List<string> args) {
        args.Add("-c");
        args.Add("check_for_update_on_startup=false");
    }

    static void AddReviewerArg(List<string> args, LauncherContext ctx) {
        if (CodexPosturePolicy.Reviewer(ctx.Work, ctx.IsReview, ctx.IsReviewFlow, ctx.CodexPosture) is not { } reviewer) return;

        args.Add("-c");
        args.Add($"approvals_reviewer={TomlString(reviewer)}");
    }

    /// Local launch: emit the mandatory daemon-level flags Codex always needs, then append
    /// the user's verbatim post-`--` args. A user duplicate of a mandatory flag is rejected
    /// outright (relying on Codex's arg precedence to make ours win is fragile).
    public LaunchArgs BuildPassthrough(LauncherContext ctx, IReadOnlyList<string> userArgs) {
        string[] mandatory = ["--cd", "--no-alt-screen"];

        foreach (var m in mandatory) {
            if (userArgs.Contains(m)) {
                throw new ArgumentException($"{m} is set by kcap and cannot be overridden in `agent start codex -- …`");
            }
        }

        // --cd sets the working dir; --no-alt-screen keeps the mirror/replay on the primary
        // screen. sandbox/approval defaults match the hosted path but stay user-overridable.
        var args = new List<string> {
            "--cd", ctx.Worktree.Path,
            "--sandbox", "workspace-write",
            "--ask-for-approval", "on-request",
            "--no-alt-screen"
        };
        SkipUpdateCheck(args);
        ForwardSessionLookupToConfiguredServers(args, ctx);
        args.AddRange(userArgs);

        return new([.. args], McpConfigPath: null);
    }

    public void Cleanup(AgentInstance agent) {
        // No-op: config.toml trust entries are intentionally persistent.
    }

    static bool HooksInstalledIn(string hooksPath) {
        if (!File.Exists(hooksPath)) return false;

        try {
            var root = JsonNode.Parse(File.ReadAllText(hooksPath)) as JsonObject;

            return root is not null && CodexHooksParser.HasCapacitorHooksFor(root, CriticalHookEvents);
        } catch {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Read-only Codex agent {AgentId} runs in Codex's legacy read-only sandbox, "
        + "since Codex {Version} is not known to take the guest permissions profile (verified on " + CodexGuestPermissions.ProfileSince + "): "
        + "it can read the whole disk, the home included; it cannot write, reach the network or search the web, and its shell "
        + "gets only the core environment")]
    partial void LogGuestOnLegacySandbox(string agentId, string version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Codex {Version} is not known to take mcp_servers env_vars (added in " + EnvVarsSince + "); its kcap MCP servers get no session lookup")]
    partial void LogSessionLookupWithheld(string version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to overlay .codex settings for agent {AgentId} (continuing)")]
    partial void LogOverlayFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to pre-trust worktree for agent {AgentId} (continuing)")]
    partial void LogTrustFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Tools array of length {Count} ignored for vendor=codex (no allowlist concept) — agent {AgentId}")]
    partial void LogToolsIgnoredForCodex(string agentId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {AgentId}: codex retired model '{Requested}'; launching with '{Migrated}' from its own acknowledged migration map, which is what codex would resolve after prompting.")]
    partial void LogModelMigrated(string agentId, string requested, string migrated);

    [LoggerMessage(Level = LogLevel.Warning, Message = "MCP allowlist entry '{Name}' is not a kcap-owned server — skipping (agent {AgentId})")]
    partial void LogAllowlistEntryUnknown(string name, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "MCP allowlist entry '{Name}' can start flows — stripped (agent {AgentId})")]
    partial void LogAllowlistEntryStripped(string name, string agentId);
}

/// <summary>
/// Codex-owned reviewer MODEL override policy. Recognizes the genuinely-known OpenAI/Codex model slug
/// families (<c>gpt-*</c>, the <c>o1</c>/<c>o3</c>/<c>o4</c> reasoning series, and <c>codex-*</c>) and
/// canonicalizes to a SLUG-level equivalence key (<c>codex/&lt;slug&gt;</c>). Unlike Claude, Codex slugs
/// are stable — there is no alias→dated resolution — so the requested slug and the concrete launched
/// slug match at the slug level, and the slug itself is the stable anchor. No central model table: this
/// policy lives entirely inside the Codex launcher.
/// </summary>
internal sealed class CodexReviewerModelResolver : IReviewerModelResolver {
    public static readonly CodexReviewerModelResolver Instance = new();

    CodexReviewerModelResolver() { }

    public string Vendor        => "codex";
    public string PolicyVersion => "codex-reviewer-model-v1";

    /// <summary>Genuinely-known OpenAI/Codex model-slug family prefixes. Recognizing by family prefix
    /// (rather than an exhaustive dated catalog) keeps this minimal while covering <c>gpt-5</c>,
    /// <c>gpt-5-codex</c>, <c>gpt-4.1</c>, the <c>o1</c>/<c>o3</c>/<c>o4</c> reasoning series, and
    /// <c>codex-mini-latest</c>. A slug matching a family prefix but not a real model still fails at
    /// launch (Codex rejects it), never a resolution-level false accept of another vendor's model.</summary>
    static readonly string[] KnownPrefixes = ["gpt-", "o1", "o3", "o4", "codex"];

    public ReviewerModelResolution Resolve(string requestedModel) {
        if (!ReviewerModelSyntax.IsWellFormed(requestedModel))
            return new(ReviewerModelDisposition.Invalid, DiagnosticCode: "malformed_model_id");

        var raw   = requestedModel.Trim();
        var lower = raw.ToLowerInvariant();

        var recognized = KnownPrefixes.Any(p => lower.StartsWith(p, StringComparison.Ordinal));
        if (!recognized)
            return new(ReviewerModelDisposition.Unavailable);

        // Codex slugs are stable (no alias→dated resolution), so the canonical slug itself is the
        // stable equivalence anchor — the requested slug and the concrete launched slug match at the
        // slug level.
        return new(
            ReviewerModelDisposition.Accept,
            CanonicalRequestedModel: lower,
            LaunchModel: raw,                   // passed through to the launcher verbatim
            EquivalenceKey: $"codex/{lower}");  // anchor
    }
}
