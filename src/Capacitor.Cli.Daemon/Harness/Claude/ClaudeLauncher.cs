using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Commands;
using Capacitor.Cli.Core.Config;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Core.GroupChats;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Core.Mcp;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Services.ContextLog;
using Capacitor.Models.Transcripts.Harness.Claude;
using Microsoft.Extensions.Logging;

namespace Capacitor.Cli.Daemon.Harness.Claude;

internal sealed partial class ClaudeLauncher(
        DaemonConfig            config,
        HarnessRegistry         harnesses,
        ILogger<ClaudeLauncher> logger
    ) : IHostedAgentLauncher {

    public string Vendor  => "claude";
    public string CliPath => harnesses.LaunchCommand(HarnessId.Claude, config.ClaudePath);
    public bool   SupportsUnattended => true;
    public bool   SupportsPrReview   => true;

    /// <summary>Claude owns its own reviewer-model policy (aliases + dated concrete ids → family-level
    /// equivalence key). Stateless singleton.</summary>
    public IReviewerModelResolver? ReviewerModelResolver => ClaudeReviewerModelResolver.Instance;

    public bool IsAvailable() => config.Binaries.Finds(CliPath);

    public IReadOnlyList<string> ContextCapabilities(string? cliVersion) => [HostedVendorCapabilities.ReservedServer];

    ClaudePaths PathsFor(ResolvedAccount? account) =>
        account is null ? harnesses.Of<ClaudeHarness>().Paths : AccountLayouts.Claude(config.Home, account.Directory);

    static readonly Lock                  TrustWriteLock   = new();
    static readonly JsonSerializerOptions IndentedJsonOpts = new() { WriteIndented = true };

    // Strict + empty MCP config: --strict-mcp-config makes this authoritative (ignores
    // ~/.claude.json and project .mcp.json), and the empty map loads zero servers — so an
    // unattended review-flow reviewer cannot recursively invoke kcap-flows. Emitted as a
    // constant string (not a built JsonNode) to stay AOT-safe.
    const string EmptyMcpConfig = """{"mcpServers":{}}""";

    /// <summary>Every built-in that writes, runs a command or starts a subagent. MultiEdit is gone from current
    /// builds, which warn on a rule naming no tool; older builds still have it.</summary>
    const string WritingTools = "Agent,Edit,MultiEdit,Write,NotebookEdit,Bash,PowerShell";

    /// <summary>The only built-ins a read-only launch offers. The deny-list alone leaves EnterWorktree, which creates a
    /// git worktree without asking, Workflow and whatever a later build adds.</summary>
    const string ReadingTools = "Read,Grep,Glob";

    public AgentPostureEnforcement PostureEnforcement { get; } = new(EnforcesReadOnly: true, AppliesLive: false);

    /// <summary>The <c>--help</c> text of the Claude a launch command runs, or null when it cannot be read.</summary>
    internal Func<string, string?> ReadHelp {
        get => _readHelp ?? ReadInstalledHelp;
        init => _readHelp = value;
    }

    readonly Func<string, string?>? _readHelp;

    readonly Lock _helpLock = new();
    (string Path, DateTime? WrittenAt, string Help)? _help;

    /// <summary>The help of the binary the PTY spawn runs: the command resolved on the daemon's search path, which finds an
    /// npm install's <c>claude.cmd</c> on Windows where a bare name does not. Kept per path and modification time; a
    /// failed read is not kept, so the next launch reads again.</summary>
    string? ReadInstalledHelp(string command) {
        var resolved = config.Binaries.Resolve(command) ?? command;
        DateTime? writtenAt;
        try {
            writtenAt = File.Exists(resolved) ? File.GetLastWriteTimeUtc(resolved) : null;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            writtenAt = null;
        }

        lock (_helpLock) {
            if (_help is { } known && known.Path == resolved && known.WrittenAt == writtenAt) return known.Help;
        }
        if (CliHelpText.Read(resolved) is not { } help) return null;

        lock (_helpLock) _help = (resolved, writtenAt, help);
        return help;
    }

    static bool OffersNoChrome(string? help) => help?.Contains("--no-chrome", StringComparison.Ordinal) == true;

    static bool OffersDontAsk(string? help) => help?.Contains($"\"{ClaudePermissionModes.DontAsk}\"", StringComparison.Ordinal) == true;

    /// <summary>Tool sources a read-only launch turns off that <c>--strict-mcp-config</c> does not cover: Claude in Chrome
    /// (added from the user's settings), claude.ai connectors and an IDE connection. And an entrypoint of the guest's own:
    /// Claude offers <c>EndConversation</c> only to its <c>cli</c> entrypoint, past any deny rule or <c>--tools</c> list,
    /// and a chat it ends refuses all input while the process lives on. kcap reads this entrypoint as interactive.</summary>
    static readonly IReadOnlyDictionary<string, string> ReadOnlyEnv = new Dictionary<string, string>(StringComparer.Ordinal) {
        ["ENABLE_CLAUDEAI_MCP_SERVERS"]  = "false",
        ["CLAUDE_CODE_AUTO_CONNECT_IDE"] = "false",
        ["CLAUDE_CODE_ENTRYPOINT"]       = "kcap-guest",
    };

    /// <summary>In-process servers that <c>--strict-mcp-config</c> does not cover: Claude in Chrome, added from the user's
    /// settings, and an IDE's server. Denied whatever the environment says, since settings can set it back.</summary>
    const string IntegrationServers = "mcp__claude-in-chrome,mcp__ide";

    /// <summary>A built-in Claude 2.1.309 marks read-only, so it runs without asking, though two calls end the
    /// conversation: a guest's group text could have it called.</summary>
    const string GuestDeniedTools = "EndConversation";

    public void Prepare(LauncherContext ctx) {
        if (ctx is { IsReviewFlow: true, Work: WorkLocation.BorrowedCwd })
            throw new UnattendedReviewPolicyException(
                "Claude borrowed review flows are not certified; retry with an owned review worktree.");
        var paths = PathsFor(ctx.Account);

        // A borrowed cwd, a resumed session's own directory and a shared workspace's tree are configured by whoever
        // owns them: no overlay, .mcp.json or settings.local.json. A shared tree was trusted, if at all, in its host's
        // account, and an untrusted one opens on a dialog no hosted launch answers, so the guest's own account trusts it.
        if (ctx.Work == WorkLocation.Shared) {
            try {
                TrustWorktreeInClaudeConfig(ctx.Worktree.Path, paths);
            } catch (Exception ex) {
                LogTrustWorktreeFailed(ex, ctx.AgentId);
            }
        }

        if (ctx.Work is WorkLocation.BorrowedCwd or WorkLocation.InPlace or WorkLocation.Shared) return;

        // Overlay .claude/ local settings from source repo into worktree.
        try {
            var sourceClaudeDir = Path.Combine(ctx.SourceRepoPath, ".claude");
            var destClaudeDir   = Path.Combine(ctx.Worktree.Path, ".claude");

            if (Directory.Exists(sourceClaudeDir)) {
                FileSystemOverlay.OverlayDirectory(sourceClaudeDir, destClaudeDir);
            }

            SymlinkClaudeProjectDir(ctx.SourceRepoPath, ctx.Worktree.Path, paths);
        } catch (Exception ex) {
            LogOverlayFailed(ex, ctx.AgentId);
        }

        try {
            WriteMcpConfig(ctx.SourceRepoPath, ctx.Worktree.Path, paths, config.KcapCliPath);
        } catch (Exception ex) {
            LogMcpConfigFailed(ex, ctx.AgentId);
        }

        try {
            TrustWorktreeInClaudeConfig(ctx.Worktree.Path, paths);
        } catch (Exception ex) {
            LogTrustWorktreeFailed(ex, ctx.AgentId);
        }

        try {
            if (ctx.Tools is { Length: > 0 }) {
                MergeToolPermissions(ctx.Worktree.Path, ctx.Tools);
            }
        } catch (Exception ex) {
            LogToolPermissionsFailed(ex, ctx.AgentId);
        }
    }

    public bool SupportsResume => true;

    public bool ReportsLostWork(string? transcriptPath) => transcriptPath is not null && ClaudeLostWork.IsReported(transcriptPath);

    /// <summary>Without it a resumed session that ends on an unanswered prompt comes back idle, and writes
    /// "No response requested." in the prompt's place once the next prompt arrives.</summary>
    public string? CutTurnRerunVariable => "CLAUDE_CODE_RESUME_INTERRUPTED_TURN";

    public bool SupportsReviewerResume => true;

    /// <summary>The plugin carries Claude's hooks, so a launch without it reports nothing. Read after
    /// <see cref="Prepare"/>, which copies a project-scoped install into the worktree.</summary>
    public bool HooksWired(LauncherContext ctx) => ClaudePluginInstaller.RunsHooks(PathsFor(ctx.Account).UserSettings, ctx.Worktree.Path);

    /// <summary>SessionStart fires once the REPL is up, behind onboarding, trust and whatever other
    /// startup screen a release adds.</summary>
    public bool SessionStartMeansComposerUp => true;

    /// <summary>Ink turns bracketed paste on as an input mounts and off as it unmounts. A startup
    /// dialog mounts one too, which is what the SessionStart hold is for; SessionStart alone is not
    /// enough either, as it can fire before the composer mounts and a paste then is dropped.</summary>
    public bool BracketedPasteMeansComposerUp => true;

    public LaunchArgs BuildArgs(LauncherContext ctx) {
        var args = new List<string>();
        string? mcpConfigPath = null;
        IReadOnlyDictionary<string, string>? readOnlyEnv = null;

        if (ctx is { IsReview: true, ReviewLaunch: { } launch }) {
            mcpConfigPath = launch.McpConfigPath;

            args.Add("--mcp-config");
            args.Add(launch.McpConfigPath!);
            args.Add("--permission-mode");
            args.Add(ClaudePermissionModes.Auto);
            args.Add("--allowedTools");
            args.Add(ReviewerAllowedTools([ReviewLaunchBuilder.McpServerName]));

            // Mirrors CodexLauncher.AddModelArg's sentinel check: "default" means "let the
            // vendor resolve its own configured default model" and must never be forwarded
            // literally — the real Claude CLI has no model named "default".
            if (!string.IsNullOrEmpty(ctx.Model) && !string.Equals(ctx.Model, "default", StringComparison.OrdinalIgnoreCase)) {
                args.Add("--model");
                args.Add(ctx.Model);
            }

            if (!string.IsNullOrEmpty(ctx.Prompt)) {
                args.Add("--");
                args.Add(ctx.Prompt);
            }
        } else {
            // Review-flow reviewers (LaunchKind.ReviewFlow) run unattended in auto mode, with only
            // the servers the daemon whitelists, so the reviewer can't recursively start a nested
            // review flow. Interactive (Default) agents keep their mode + configured MCP servers.
            if (ctx.ResumeSessionId is { Length: > 0 } resumeId) {
                // Transcript discovery records the id dashless. Claude reads anything but a dashed
                // UUID as a picker search term, and the pasted prompt then lands in that search box.
                args.Add("--resume");
                args.Add(Guid.TryParse(resumeId, out var resumeGuid) ? resumeGuid.ToString("D") : resumeId);
            } else if (ctx.PinnedSessionId is { Length: > 0 } pinnedId) {
                args.Add("--session-id");
                args.Add(pinnedId);
            }

            if (ctx.IsReviewFlow) {
                // A borrowed reviewer runs in the user's REAL checkout, where auto mode would let
                // the classifier approve writes; the --disallowedTools deny-list below removes the
                // write/execute surface instead. Deliberately NOT --permission-mode plan — that
                // reshapes tool use more broadly and can block/reshape the injected flow-result
                // MCP tool too.
                // Auto mode can still prompt, and only kcap's permission hook answers a prompt nobody
                // watches. Without it, a prompt would wait in the terminal until the round times
                // out, so Claude is told to deny instead of asking. That mode honours the checkout's
                // own allow rules where auto mode drops a blanket one, so the reviewer also loses
                // the write/execute surface below.
                var dontAsk = ctx.Work != WorkLocation.BorrowedCwd && !HooksWired(ctx);
                if (ctx.Work != WorkLocation.BorrowedCwd) {
                    args.Add("--permission-mode");
                    args.Add(dontAsk ? ClaudePermissionModes.DontAsk : ClaudePermissionModes.Auto);
                }

                args.Add("--strict-mcp-config");
                args.Add("--mcp-config");
                // the strict config now whitelists exactly the kcap-flow-result
                // submission server; the empty map remains the fallback when the daemon has
                // no server URL / kcap path configured.
                args.Add(BuildReviewFlowMcpConfig(ctx));
                // The result channel is the round's only output: a classifier refusal of it hangs
                // the round to the flow timeout, so it and the whitelisted read tools are allowed outright.
                args.Add("--allowedTools");
                args.Add(ReviewerAllowedTools([KcapMcpRegistry.ReservedResultChannelId, .. AllowlistServers(ctx)]));
                // Disallow the built-in Agent (subagent) tool. Subagents do NOT inherit
                // --mcp-config (see ClaudeCliRunner), so a spawned subagent would re-read the
                // ambient user/project MCP config — which on a flows-enabled machine includes
                // the user-scoped kcap-flows server — and could recursively start a nested
                // flow, escaping the empty-MCP boundary above. The reviewer keeps Read/Grep/
                // Bash etc.; it just can't fan out subagents.
                //
                // For a borrowed or dontAsk reviewer, additionally deny the write/execute surface —
                // Edit/MultiEdit/Write/NotebookEdit/Bash/PowerShell — composed into the SAME --disallowedTools
                // value: the Claude CLI takes one comma-or-space-separated list per flag, not
                // repeated flags, so both denials must be merged into a single argument. A deny
                // outranks any allow rule; Read/Grep/Glob and the flow-result MCP tool stay available.
                args.Add("--disallowedTools");
                args.Add(ctx.Work == WorkLocation.BorrowedCwd || dontAsk ? WritingTools : "Agent");
            } else if (ctx.Posture == AgentPostures.ReadOnly) {
                // Whatever was asked: anything that would prompt (a read outside the tree) is refused, since no guest's
                // prompt may reach the owner; the reserved server's tools are allowed below. A Claude without dontAsk asks.
                // Not plan mode: it can block the reserved server's tools and ends a turn asking to leave plan mode.
                var help = ReadHelp(CliPath);
                args.Add("--permission-mode");
                args.Add(OffersDontAsk(help) ? ClaudePermissionModes.DontAsk : ClaudePermissionModes.Manual);
                args.Add("--tools");
                args.Add(ReadingTools);
                args.Add("--disallowedTools");
                args.Add($"{WritingTools},{GuestDeniedTools},{IntegrationServers}");
                // Only the --mcp-config files load: no plugin, user or repository server. Claude in Chrome is not one of
                // them, so it is denied above and, where the build takes it, switched off.
                args.Add("--strict-mcp-config");
                if (OffersNoChrome(help)) args.Add("--no-chrome");
                readOnlyEnv = ReadOnlyEnv;
                if (ctx.ContextServer is null) {
                    args.Add("--mcp-config");
                    args.Add(EmptyMcpConfig);
                }
            } else if (ctx.PermissionMode is { Length: > 0 } permissionMode) {
                args.Add("--permission-mode");
                args.Add(permissionMode);
            }

            // A file rather than inline JSON, so the bridge file's path stays out of argv.
            if (ctx.ContextServer is { } contextServer) {
                args.Add("--mcp-config");
                args.Add(ContextServerConfigFiles.WriteClaude(contextServer, config.CapacitorPath));
                args.Add("--allowedTools");
                args.Add(string.Join(',', contextServer.ClaudeToolNames));
            }

            // A shared tree's guest gets its attachments in the daemon store, outside the tree.
            if (ctx is { Work: WorkLocation.Shared, AttachmentsDirectory: { } attachments }) {
                args.Add("--add-dir");
                args.Add(attachments);
            }

            if (!string.IsNullOrEmpty(ctx.Effort)) {
                args.Add("--effort");
                args.Add(ctx.Effort);
            }

            // Mirrors CodexLauncher.AddModelArg's sentinel check — see the review-detail branch
            // above for why "default" must never be forwarded literally.
            if (!string.IsNullOrEmpty(ctx.Model) && !string.Equals(ctx.Model, "default", StringComparison.OrdinalIgnoreCase)) {
                args.Add("--model");
                args.Add(ctx.Model);
            }

            if (!string.IsNullOrEmpty(ctx.Prompt)) {
                args.Add("--");
                args.Add(ctx.Prompt);
            }
        }

        return new LaunchArgs(args.ToArray(), mcpConfigPath, Env: readOnlyEnv);
    }

    /// <summary>Exact allow rules for the unattended-safe tools of the kcap servers a reviewer is
    /// launched with, taken from <see cref="KcapMcpRegistry"/> so a second list cannot drift.</summary>
    internal static string ReviewerAllowedTools(IEnumerable<string> servers) =>
        string.Join(",", servers.Distinct(StringComparer.Ordinal).SelectMany(server => UnattendedSafeTools(server)
            .Order(StringComparer.Ordinal)
            .Select(tool => $"mcp__{server}__{tool}")));

    static IEnumerable<string> UnattendedSafeTools(string server) =>
        KcapMcpRegistry.IsReservedResultChannel(server)
            ? KcapMcpRegistry.ReservedResultChannelUnattendedSafeTools
            : KcapMcpRegistry.ReviewFlowUnattendedSafeTools.TryGetValue(server, out var tools) ? tools : [];

    /// <summary>The allowlisted servers <see cref="BuildReviewFlowMcpConfig"/> can materialize.</summary>
    static IEnumerable<string> AllowlistServers(LauncherContext ctx) =>
        (ctx.McpAllowlist ?? []).Select(KcapMcpRegistry.Resolve)
                                .Where(d => d is { StartsFlows: false })
                                .Select(d => d!.Id);

    /// <summary>Strict whitelist for review-flow reviewers — exactly the
    /// kcap-flow-result submission server, or the empty map when the daemon has no server
    /// URL / kcap path (zero servers is the recursion-safe default). Built via JsonNode
    /// string casts — JsonValue.Create / collection expressions lower to generic Add&lt;T&gt;
    /// and trip NativeAOT (IL3050).
    /// D-c: on the non-empty path, also materializes the flow definition's
    /// <see cref="LauncherContext.McpAllowlist"/> into the same mcpServers object — each name
    /// resolved against the kcap-owned <see cref="KcapMcpRegistry"/> (never ambient user
    /// config), unknown names skipped, flow-starting servers stripped regardless of listing.
    /// Allowlist servers get KCAP_URL only — never KCAP_FLOW_AGENT_ID, which is exclusive to
    /// the flow-result submission channel.</summary>
    string BuildReviewFlowMcpConfig(LauncherContext ctx) {
        if (string.IsNullOrWhiteSpace(config.ServerUrl) || string.IsNullOrWhiteSpace(config.CapacitorPath)) return EmptyMcpConfig;

        var argsNode = new JsonArray();
        argsNode.Add((JsonNode?)"mcp");
        argsNode.Add((JsonNode?)"flow-result");

        var server = new JsonObject {
            ["command"] = config.CapacitorPath,
            ["args"]    = argsNode,
            ["env"]     = new JsonObject {
                [ProfileOverrides.UrlVar] = config.ServerUrl,
                ["KCAP_FLOW_AGENT_ID"]    = ctx.AgentId
            }
        };

        var mcpServers = new JsonObject { ["kcap-flow-result"] = server };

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

            var entryArgs = new JsonArray();
            foreach (var a in descriptor.Args) entryArgs.Add((JsonNode?)a);

            mcpServers[descriptor.Id] = new JsonObject {
                ["command"] = config.CapacitorPath,
                ["args"]    = entryArgs,
                ["env"]     = new JsonObject {
                    [ProfileOverrides.UrlVar] = config.ServerUrl
                }
            };
        }

        return new JsonObject { ["mcpServers"] = mcpServers }.ToJsonString();
    }

    /// Forwards the user's post-`--` args (cwd is set via forkpty chdir), pinning a fresh session id
    /// in front of them unless they already choose the session: in place, every Claude session in the
    /// folder shares the cwd, so only the id tells this agent's transcript from the user's own.
    public LaunchArgs BuildPassthrough(LauncherContext ctx, IReadOnlyList<string> userArgs) {
        var mode = ClaudePermissionModeArgs.Selected(userArgs);

        if (ClaudeSessionArgs.SelectsSession(userArgs, out var chosen)) return new([.. userArgs], McpConfigPath: null, chosen, mode);

        var pinned = Guid.NewGuid().ToString();

        return new(["--session-id", pinned, .. userArgs], McpConfigPath: null, pinned, mode);
    }

    public void Cleanup(AgentInstance agent) {
        CleanupTreeLinks(agent);
        CleanupKeepingTreeLinks(agent);
    }

    public void CleanupTreeLinks(AgentInstance agent) {
        // Prepare links nothing into a directory it does not own, so a link found there is not its own.
        if (agent.Work is not (WorkLocation.BorrowedCwd or WorkLocation.InPlace or WorkLocation.Shared)) {
            try { RemoveClaudeProjectSymlink(agent.Worktree.Path, PathsFor(agent.Account)); } catch (Exception ex) {
                LogCleanupSymlinkFailed(ex, agent.Id);
            }
        }
    }

    public void CleanupKeepingTreeLinks(AgentInstance agent) {
        if (agent.McpConfigPath is not null) {
            try { File.Delete(agent.McpConfigPath); } catch (Exception ex) {
                LogCleanupMcpConfigFailed(ex, agent.Id);
            }
        }
    }

    /// <summary>
    /// Merges dialog-selected tool names into the worktree's .claude/settings.local.json
    /// permissions.allow array. Existing granular rules (e.g. "Bash(git:*)") are preserved;
    /// dialog selections add broad tool-level entries (e.g. "Bash").
    /// </summary>
    internal static void MergeToolPermissions(string worktreePath, string[] tools) {
        var settingsPath = Path.Combine(worktreePath, ".claude", "settings.local.json");

        JsonNode? root = null;

        if (File.Exists(settingsPath)) {
            try {
                root = JsonNode.Parse(File.ReadAllText(settingsPath));
            } catch {
                // Malformed JSON — start fresh
            }
        }

        if (root is not JsonObject rootObj) {
            rootObj = [];
        }

        if (rootObj["permissions"] is not JsonObject permissions) {
            permissions            = [];
            rootObj["permissions"] = permissions;
        }

        if (permissions["allow"] is not JsonArray allow) {
            allow                = [];
            permissions["allow"] = allow;
        }

        var existing = new HashSet<string>(
            allow.Select(n => (n as JsonValue)?.TryGetValue<string>(out var s) == true ? s : null)
                .Where(s => s != null)!
        );

        foreach (var tool in tools) {
            if (!existing.Contains(tool)) {
                allow.Add((JsonNode)JsonValue.Create(tool));
                existing.Add(tool);
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);

        File.WriteAllText(settingsPath, rootObj.ToJsonString(IndentedJsonOpts));
    }

    /// <summary>
    /// Links the layout's <c>projects/</c> entry for the worktree to the source repository's, so
    /// project-level permissions, settings and memory are shared with the hosted agent.
    /// </summary>
    static void SymlinkClaudeProjectDir(string sourceRepoPath, string worktreePath, ClaudePaths paths) {
        if (!Directory.Exists(paths.Projects)) {
            return;
        }

        var sourceProjDir = paths.ProjectDir(sourceRepoPath);

        if (!Directory.Exists(sourceProjDir)) {
            return;
        }

        var worktreeProjDir = paths.ProjectDir(worktreePath);

        // Don't clobber an existing directory or symlink
        if (Path.Exists(worktreeProjDir)) {
            return;
        }

        if (OperatingSystem.IsWindows()) CreateJunction(worktreeProjDir, sourceProjDir);
        else Directory.CreateSymbolicLink(worktreeProjDir, sourceProjDir);
    }

    /// A symlink on Windows needs Developer Mode or elevation, so the link is refused ("A required
    /// privilege is not held") and the agent loses the project's memory and permissions. A directory
    /// junction needs neither, and .NET reads and deletes it as the link it is.
    [SupportedOSPlatform("windows")]
    internal static void CreateJunction(string link, string target) => WindowsJunction.Create(link, target);

    /// <summary>
    /// Removes the layout's <c>projects/</c> entry for the worktree when it is a link, never a real directory.
    /// </summary>
    static void RemoveClaudeProjectSymlink(string worktreePath, ClaudePaths paths) {
        var info = new DirectoryInfo(paths.ProjectDir(worktreePath));

        if (info is { Exists: true, LinkTarget: not null }) {
            info.Delete();
        }
    }

    /// <summary>
    /// Matches Claude Code's <c>projects[]</c> key normalisation: absolute + collapsed, and
    /// on Windows with forward slashes (Claude runs <c>path.normalize(p).replaceAll("\\","/")</c>).
    /// Writing the raw Windows path instead makes our pre-trust write invisible to Claude.
    /// </summary>
    internal static string NormalizeClaudeProjectKey(string path) {
        var full = Path.GetFullPath(path);

        return OperatingSystem.IsWindows() ? full.Replace('\\', '/') : full;
    }

    internal static void TrustWorktreeInClaudeConfig(string worktreePath, ClaudePaths paths) {
        // Serialize against concurrent agent launches. paths.UserConfigJson is shared by every
        // launch under the layout and {worktree}/.claude/settings.local.json is touched by
        // MergeToolPermissions on the same path; interleaved reads and writes could drop updates
        // or write truncated JSON.
        lock (TrustWriteLock) {
            // Workspace trust lives in the layout's .claude.json under projects[path]; the file may
            // not exist yet.
            var claudeJsonPath = paths.UserConfigJson;

            // The in-process lock above serializes only THIS daemon; every kcap writer of
            // paths.UserConfigJson must also take the shared cross-process lock, or this write can
            // land between another writer's inside-lock re-read and its rename (e.g. doctor
            // --clean) and be silently overwritten. See ConfigFileLock.
            using var _ = ConfigFileLock.Acquire(claudeJsonPath);

            var root = LoadJsonObject(claudeJsonPath);

            if (root["projects"] is not JsonObject projects) {
                projects         = [];
                root["projects"] = projects;
            }

            // Claude Code keys projects[] by a normalised path, and on Windows that
            // normalisation converts backslashes to forward slashes (its `path.normalize`
            // then `.replaceAll("\\","/")`). If we write the raw backslash path here, Claude
            // looks up the forward-slash key, misses our entry, and shows the "Quick safety
            // check" trust dialog — the hosted agent then hangs at the prompt forever, never
            // starts a session, and the UI stays on "Waiting for session to start…" with an
            // empty terminal (Windows-only; POSIX paths already match). Write under the same
            // normalised key Claude reads.
            var trustKey = NormalizeClaudeProjectKey(worktreePath);

            if (projects[trustKey] is not JsonObject entry) {
                entry              = [];
                projects[trustKey] = entry;
            }

            var alreadyTrusted = entry["hasTrustDialogAccepted"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
            // The auto-mode offer opens after a first reply, with nobody at the terminal, and would take
            // the next remote message as its answer.
            var offerSeen = root["hasSeenAutoDefaultNudge"] is JsonValue nv && nv.TryGetValue<bool>(out var nb) && nb;

            if (!alreadyTrusted || !offerSeen) {
                entry["hasTrustDialogAccepted"] = true;
                root["hasSeenAutoDefaultNudge"] = true;
                WriteJsonAtomic(claudeJsonPath, root);
            }

            // Claude asks about every .mcp.json server not approved or rejected by name, in this
            // per-worktree settings file. Its own .mcp.json holds what WriteMcpConfig copied in, so it is
            // approved; Claude also reads every .mcp.json above its cwd up to the filesystem root (the
            // source repository's and beyond), which a hosted agent must not run.
            var serverNames = ReadMcpJsonServerNames(worktreePath);
            var rejected    = AncestorMcpJsonServerNames(worktreePath).Except(serverNames).ToList();

            if (serverNames.Count == 0 && rejected.Count == 0) return;

            var settingsDir  = Path.Combine(worktreePath, ".claude");
            var settingsPath = Path.Combine(settingsDir, "settings.local.json");

            Directory.CreateDirectory(settingsDir);

            var settings = LoadJsonObject(settingsPath);
            var sDirty   = false;

            if (serverNames.Count > 0) {
                var allEnabled = settings["enableAllProjectMcpServers"] is JsonValue ev
                 && ev.TryGetValue<bool>(out var eb)
                 && eb;

                if (!allEnabled) {
                    settings["enableAllProjectMcpServers"] = true;
                    sDirty                                 = true;
                }
            }

            sDirty |= AddServerNames(settings, "enabledMcpjsonServers", serverNames);
            sDirty |= AddServerNames(settings, "disabledMcpjsonServers", rejected);

            if (sDirty) {
                WriteJsonAtomic(settingsPath, settings);
            }
        }
    }

    /// <summary>Adds <paramref name="names"/> to the string array <paramref name="key"/>; true when it grew.</summary>
    static bool AddServerNames(JsonObject settings, string key, IEnumerable<string> names) {
        var known = new HashSet<string>();

        if (settings[key] is JsonArray arr) {
            foreach (var item in arr) {
                if (item is JsonValue jv && jv.TryGetValue<string>(out var s)) {
                    known.Add(s);
                }
            }
        }

        var before = known.Count;
        known.UnionWith(names);

        if (known.Count == before) return false;

        // Parsed rather than built: JsonArray.Add(string) / JsonValue.Create<string> need dynamic code under AOT.
        settings[key] = JsonNode.Parse("[" + string.Join(",", known.Select(n => $"\"{JsonEncodedText.Encode(n)}\"")) + "]");

        return true;
    }

    /// <summary>Servers declared by the <c>.mcp.json</c> in every directory above the worktree, up to and
    /// including the filesystem root: Claude's lookup does not stop at the repository root.</summary>
    static List<string> AncestorMcpJsonServerNames(string worktreePath) {
        List<string> names = [];

        for (var dir = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktreePath)));
             dir is not null;
             dir = Path.GetDirectoryName(dir))
            names.AddRange(ReadMcpJsonServerNames(dir));

        return names;
    }

    /// <summary>
    /// Loads a JSON object from disk, tolerating missing files and non-object roots
    /// by returning a fresh <see cref="JsonObject"/>. Ensures pre-trust logic never
    /// throws on an unexpected config shape and reintroduces the launch hang.
    /// </summary>
    static JsonObject LoadJsonObject(string path) {
        if (!File.Exists(path)) return new JsonObject();

        try {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject();
        } catch {
            return new JsonObject();
        }
    }

    /// <summary>
    /// Writes JSON to <paramref name="path"/> via a sibling temp file + atomic
    /// rename (POSIX <c>rename(2)</c> / Win32 <c>MoveFileEx</c> with replace).
    /// A crash or concurrent reader never sees a truncated file — either the
    /// previous contents or the new contents, never a partial write.
    ///
    /// On Unix the target's existing permissions are PRESERVED across the temp+rename: rename(2)
    /// swaps in the temp's inode, so a temp created under the umask (0644) would silently RELAX a
    /// 0600 <c>settings.json</c> (which may hold secrets under <c>env</c>). The temp is stamped with
    /// the target's current mode before creation, or 0600 for a brand-new file. No-op on Windows.
    /// </summary>
    internal static void WriteJsonAtomic(string path, JsonNode root) {
        // The temp file is written alongside the target, so the destination dir must
        // exist. With CLAUDE_CONFIG_DIR set, ~/.claude.json relocates to
        // $CLAUDE_CONFIG_DIR/.claude.json, whose dir may not exist yet on a fresh/
        // relocated config — create it so the trust write doesn't throw.
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);

        var createMode = ResolveCreateMode(path);

        var tmp = path + ".tmp-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N");

        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (createMode is { } m && !OperatingSystem.IsWindows()) options.UnixCreateMode = m;

        try {
            using (var fs = new FileStream(tmp, options))
            using (var writer = new StreamWriter(fs)) {
                writer.Write(root.ToJsonString(IndentedJsonOpts));
            }

            File.Move(tmp, path, overwrite: true);

            // Re-assert the mode on the published path (belt-and-braces against what the rename
            // carries across, and against `overwrite: true` replacing a differently-moded target).
            if (createMode is { } published && !OperatingSystem.IsWindows()) {
                try { File.SetUnixFileMode(path, published); } catch { /* best-effort */ }
            }
        } catch {
            try { File.Delete(tmp); } catch {
                /* best-effort */
            }

            throw;
        }
    }

    /// <summary>
    /// The Unix create-mode for a <see cref="WriteJsonAtomic"/> temp: the target's CURRENT mode when
    /// it already exists (preserve it — never relax a locked-down settings file), else owner-only
    /// 0600 for a brand-new file. <c>null</c> on Windows (no Unix mode to apply).
    /// </summary>
    static UnixFileMode? ResolveCreateMode(string targetPath) {
        if (OperatingSystem.IsWindows()) return null;

        try {
            return File.Exists(targetPath)
                ? File.GetUnixFileMode(targetPath)
                : UnixFileMode.UserRead | UnixFileMode.UserWrite;
        } catch {
            // If the mode can't be read, fail safe to owner-only rather than the umask default.
            return UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
    }

    static List<string> ReadMcpJsonServerNames(string directory) {
        var mcpJsonPath = Path.Combine(directory, ".mcp.json");

        if (!File.Exists(mcpJsonPath)) return [];

        try {
            var parsed  = JsonNode.Parse(File.ReadAllText(mcpJsonPath));
            var servers = parsed?["mcpServers"]?.AsObject();

            return servers is null ? [] : [..servers.Select(kv => kv.Key)];
        } catch {
            return [];
        }
    }

    internal static void WriteMcpConfig(string sourceRepoPath, string worktreePath, ClaudePaths paths,
                                        string? nativeKcapPath = null) {
        var claudeJsonPath = paths.UserConfigJson;

        if (!File.Exists(claudeJsonPath)) return;

        var root = JsonNode.Parse(File.ReadAllText(claudeJsonPath));

        // Claude keys projects[] by the normalised path (forward slashes on Windows) —
        // same reasoning as the trust write in TrustWorktreeInClaudeConfig. Fall back to
        // the raw path for entries written by older kcap builds or by hand.
        var sourceKey = NormalizeClaudeProjectKey(sourceRepoPath);

        var projectKey = root?["projects"]?[sourceKey]?["mcpServers"] is not null ? sourceKey : sourceRepoPath;
        var servers = root?["projects"]?[projectKey]?["mcpServers"]?.AsObject();

        if (servers is null || servers.Count == 0) return;

        var mcpJsonPath = Path.Combine(worktreePath, ".mcp.json");

        // Merged into the existing document (e.g. committed to git) so its other keys survive.
        var wrapper = (File.Exists(mcpJsonPath) ? JsonNode.Parse(File.ReadAllText(mcpJsonPath)) as JsonObject : null)
                   ?? new JsonObject();

        if (wrapper["mcpServers"] is not JsonObject merged) {
            merged                = new JsonObject();
            wrapper["mcpServers"] = merged;
        }

        // The kcap Claude plugin already ships its servers session-wide, so a semantically
        // canonical project-scope copy would only spawn a duplicate resident server process
        // in the agent session. Skip those — but STRUCTURALLY, never by name alone: a
        // divergent same-name entry is a user customization and follows the conflict policy
        // (merged like any other server; same name does not imply ownership). Gated on the
        // plugin being EFFECTIVELY installed (enabled registration + resolvable payload,
        // never the version marker alone): suppressing an entry is destructive, so a stale
        // marker must not authorize it — without a loadable plugin the copy is the only
        // registration.
        var pluginInstalled = ClaudePluginInstaller.IsEffectivelyInstalled(paths.UserSettings);

        // Add the layout's .claude.json servers; a repo-committed entry of the same name wins.
        foreach (var (name, value) in servers) {
            // nativeKcapPath comes from DaemonConfig (the CLI binary sibling of this daemon):
            // Environment.ProcessPath here would be kcap-daemon, misclassifying a canonical
            // absolute-path entry as divergent and copying the duplicate anyway.
            if (pluginInstalled &&
                McpRegistrationAudit.IsCanonicalKcapEntry(name, value, nativeKcapPath, projectKey))
                continue;

            if (!merged.ContainsKey(name) && value is not null) {
                var clone = value.DeepClone().AsObject();
                clone.Remove("env");
                merged[name] = clone;
            }
        }

        File.WriteAllText(mcpJsonPath, wrapper.ToJsonString(IndentedJsonOpts));
    }

    // === LoggerMessage source-generated methods ===

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to overlay .claude settings for agent {AgentId} (continuing)")]
    partial void LogOverlayFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to write .mcp.json for agent {AgentId} (continuing)")]
    partial void LogMcpConfigFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to pre-trust worktree for agent {AgentId} (continuing)")]
    partial void LogTrustWorktreeFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to merge tool permissions for agent {AgentId} (continuing)")]
    partial void LogToolPermissionsFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to remove claude project symlink for agent {AgentId}")]
    partial void LogCleanupSymlinkFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to remove mcp config for agent {AgentId}")]
    partial void LogCleanupMcpConfigFailed(Exception ex, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "MCP allowlist entry '{Name}' is not a kcap-owned server — skipping (agent {AgentId})")]
    partial void LogAllowlistEntryUnknown(string name, string agentId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "MCP allowlist entry '{Name}' can start flows — stripped (agent {AgentId})")]
    partial void LogAllowlistEntryStripped(string name, string agentId);
}

/// <summary>
/// Claude-owned reviewer MODEL override policy. Anthropic aliases (<c>opus</c>/<c>sonnet</c>/<c>haiku</c>)
/// and the dated concrete ids they resolve to (<c>claude-sonnet-4-5-20250929</c>,
/// <c>claude-3-5-sonnet-20241022</c>) both canonicalize to a FAMILY-level equivalence key
/// (<c>claude/&lt;family&gt;</c>). That family-level identity is the anchor that stays stable across the
/// Claude CLI's own alias→dated resolution — so the key produced for a requested <c>sonnet</c> at
/// preflight equals the key produced for whatever dated sonnet the CLI actually launches, which the
/// server validates by equality. No central model table: this policy lives entirely inside the Claude
/// launcher.
/// </summary>
internal sealed class ClaudeReviewerModelResolver : IReviewerModelResolver {
    public static readonly ClaudeReviewerModelResolver Instance = new();

    ClaudeReviewerModelResolver() { }

    public string Vendor        => "claude";
    public string PolicyVersion => "claude-reviewer-model-v1";

    /// <summary>Anthropic model families. Both a bare alias ("sonnet") and any claude-scoped dated
    /// concrete id ("claude-sonnet-4-5-20250929", "claude-3-5-sonnet-20241022") that carries a family
    /// token canonicalize to the family — that family is the stable equivalence anchor. Deliberately
    /// minimal (no exhaustive dated catalog, no speculative aliases).</summary>
    static readonly string[] Families = ["opus", "sonnet", "haiku"];

    public ReviewerModelResolution Resolve(string requestedModel) {
        if (!ReviewerModelSyntax.IsWellFormed(requestedModel))
            return new(ReviewerModelDisposition.Invalid, DiagnosticCode: "malformed_model_id");

        var raw   = requestedModel.Trim();
        var lower = raw.ToLowerInvariant();

        var family = ResolveFamily(lower);
        if (family is null)
            return new(ReviewerModelDisposition.Unavailable);

        return new(
            ReviewerModelDisposition.Accept,
            CanonicalRequestedModel: lower,
            LaunchModel: raw,                       // passed through to the launcher verbatim
            EquivalenceKey: $"claude/{family}");    // anchor — stable across alias→dated resolution
    }

    /// <summary>Returns the family iff exactly one known family token identifies the input: a bare alias
    /// ("sonnet"), or a claude-scoped id whose tokens include exactly one family token
    /// ("claude-sonnet-4-5-20250929", "claude-3-5-sonnet-20241022"). An unrecognized string, or an
    /// ambiguous id carrying two family tokens, returns null.</summary>
    static string? ResolveFamily(string lower) {
        foreach (var f in Families)
            if (lower == f) return f;

        // A concrete id must be claude-scoped so a stray token in some other vendor's slug can't match.
        if (!lower.StartsWith("claude-", StringComparison.Ordinal)) return null;

        string? found = null;
        foreach (var f in Families) {
            if (!ContainsToken(lower, f)) continue;
            if (found is not null) return null;     // ambiguous — two family tokens
            found = f;
        }

        return found;
    }

    /// <summary>Whether <paramref name="lower"/> contains <paramref name="token"/> delimited by
    /// non-alphanumeric boundaries, so "opus" matches "claude-opus-4-1" but not "opusplan".</summary>
    static bool ContainsToken(string lower, string token) {
        var idx = lower.IndexOf(token, StringComparison.Ordinal);
        while (idx >= 0) {
            var beforeOk = idx == 0 || !char.IsLetterOrDigit(lower[idx - 1]);
            var afterPos = idx + token.Length;
            var afterOk  = afterPos >= lower.Length || !char.IsLetterOrDigit(lower[afterPos]);
            if (beforeOk && afterOk) return true;
            idx = lower.IndexOf(token, idx + 1, StringComparison.Ordinal);
        }

        return false;
    }
}
