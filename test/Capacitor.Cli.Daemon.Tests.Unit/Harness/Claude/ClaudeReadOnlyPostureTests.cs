using System.Text.Json;
using Capacitor.Cli.Core.ContextLog;
using Capacitor.Cli.Core.GroupChats;
using Capacitor.Cli.Daemon.Harness.Claude;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Services.ContextLog;
using Capacitor.Cli.Daemon.Tests.Unit.Pty;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Claude;

/// A read-only Claude launch offers only Read, Grep, Glob and the reserved server's tools, asks before anything else, and
/// loads no MCP server but the reserved one. Verified against Claude Code 2.1.309: the deny-list alone leaves
/// EnterWorktree, which creates a git worktree without asking, and Workflow; `--tools` removes both.
public class ClaudeReadOnlyPostureTests {
    [TempHome] public required TempHome Home { get; init; }

    const string OwnKcap = "/opt/kcap/bin/kcap";

    string Worktree => Home.CreateDir("wt");

    ContextServerLaunch? _server;
    ContextServerLaunch Server => _server ??= ContextServerLaunch.For(
        Home.CreateDir("state"), ContextBridgeFiles.Write(Home.CreateDir("state"), "http://127.0.0.1:1/t"),
        [ContextServerWire.ReadLog, ContextServerWire.PostReply]);

    ClaudeLauncher NewLauncher(string? help = Help2_1_309) => new(
        new DaemonConfig { ClaudePath = "claude", ServerUrl = "", CapacitorPath = OwnKcap }, TestHarnesses.Under(Home),
        NullLogger<ClaudeLauncher>.Instance) { ReadHelp = _ => help };

    /// <summary>Claude 2.1.309's own lines for the flag, from `claude --help`.</summary>
    const string HelpWithNoChrome = "  --chrome                              Enable Claude in Chrome integration\n"
                                  + "  --no-chrome                           Disable Claude in Chrome integration\n";

    /// <summary>Claude 2.1.309's permission-mode lines, from `claude --help`.</summary>
    const string PermissionModes = "  --permission-mode <mode>              Permission mode to use for the session\n"
                                 + "                                        (choices: \"acceptEdits\", \"auto\",\n"
                                 + "                                        \"bypassPermissions\", \"manual\",\n"
                                 + "                                        \"dontAsk\", \"plan\")\n";

    const string Help2_1_309 = HelpWithNoChrome + PermissionModes;

    LauncherContext Context(string? posture, string? permissionMode = null, bool contextServer = true) =>
        new(AgentId: "guest-1", SourceRepoPath: Worktree, Worktree: new WorktreeInfo(Worktree, "wt", Worktree),
            Prompt: "answer", Model: null, Effort: null, Tools: null, IsReview: false, IsReviewFlow: false, Review: null,
            ReviewLaunch: null) {
            PermissionMode = permissionMode,
            ContextServer  = contextServer ? Server : null,
            Posture        = posture ?? AgentPostures.Write,
        };

    string[] Args(string? posture, string? permissionMode = null, bool contextServer = true) =>
        NewLauncher().BuildArgs(Context(posture, permissionMode, contextServer)).Args;

    static string? ValueAfter(string[] args, string flag) {
        var i = Array.IndexOf(args, flag);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    static string[] ValuesAfter(string[] args, string flag) =>
        [.. args.Select((a, i) => (a, i)).Where(p => p.a == flag && p.i + 1 < args.Length).Select(p => args[p.i + 1])];

    /// <summary>Claude adds its built-in Chrome integration from the user's settings (`claudeInChromeDefaultEnabled`), and
    /// `--strict-mcp-config` does not cover it: a read-only guest drove the owner's signed-in browser. The server-level
    /// deny always applies; `--no-chrome` only where the installed Claude lists it, since an unknown flag fails the launch.</summary>
    [Test]
    [Arguments(HelpWithNoChrome, true)]
    [Arguments("  --chrome    Enable Claude in Chrome integration\n", false)]
    [Arguments(null, false)]
    public async Task A_read_only_launch_turns_off_claude_in_chrome(string? help, bool noChrome) {
        var args = NewLauncher(help).BuildArgs(Context(AgentPostures.ReadOnly)).Args;

        await Assert.That(ValueAfter(args, "--disallowedTools")!.Split(',')).Contains("mcp__claude-in-chrome");
        await Assert.That(args.Contains("--no-chrome")).IsEqualTo(noChrome);
    }

    /// <summary>The deny names every tool source `--tools` and `--strict-mcp-config` leave open: the writing built-ins,
    /// Claude in Chrome and an IDE's server. A new in-process integration belongs here too. EndConversation is denied too:
    /// Claude 2.1.309 marks it read-only, so a guest could call it without asking, and two calls end the conversation.</summary>
    [Test]
    public async Task A_read_only_launch_denies_exactly_the_writing_tools_end_conversation_chrome_and_the_ide() {
        var denied = ValueAfter(Args(AgentPostures.ReadOnly), "--disallowedTools")!.Split(',');

        await Assert.That(denied).IsEquivalentTo(
            ["Agent", "Edit", "MultiEdit", "Write", "NotebookEdit", "Bash", "PowerShell", "EndConversation",
             "mcp__claude-in-chrome", "mcp__ide"]);
    }

    /// <summary>The probe runs the Claude the launch runs, resolved on the daemon's search path (an npm install is
    /// `claude.cmd` on Windows, which a bare name never starts), and a failed read is retried on the next launch rather
    /// than remembered as "no flag".</summary>
    [Test]
    public async Task The_no_chrome_probe_reads_the_resolved_claude_and_retries_a_failed_read() {
        var bin   = Home.CreateDir("probe-bin");
        var calls = Path.Combine(bin, "calls");
        var name  = OperatingSystem.IsWindows() ? "claude-b9.cmd" : "claude-b9";
        File.WriteAllText(Path.Combine(bin, name), OperatingSystem.IsWindows()
            ? $"@echo off\r\necho x>>\"{calls}\"\r\nfor /f %%c in ('type \"{calls}\" ^| find /c \"x\"') do if %%c==1 exit /b 1\r\necho   --no-chrome   Disable Claude in Chrome integration\r\n"
            : $"#!/bin/sh\necho x >> '{calls}'\n[ \"$(wc -l < '{calls}')\" -eq 1 ] && exit 1\necho '  --no-chrome   Disable Claude in Chrome integration'\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(bin, name), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var binaries = Capacitor.Cli.Core.Setup.BinaryProbe.Searching(bin);
        var launcher = new ClaudeLauncher(
            new DaemonConfig { ClaudePath = "claude-b9", ServerUrl = "", CapacitorPath = OwnKcap, Binaries = binaries },
            TestHarnesses.Under(Home, binaries), NullLogger<ClaudeLauncher>.Instance);

        var failed = launcher.BuildArgs(Context(AgentPostures.ReadOnly)).Args;
        var read   = launcher.BuildArgs(Context(AgentPostures.ReadOnly)).Args;
        var cached = launcher.BuildArgs(Context(AgentPostures.ReadOnly)).Args;

        await Assert.That(failed).DoesNotContain("--no-chrome");
        await Assert.That(read).Contains("--no-chrome");
        await Assert.That(cached).Contains("--no-chrome");
        await Assert.That(File.ReadAllLines(calls).Length).IsEqualTo(2);
    }

    /// <summary>Claude 2.1.309 offers `EndConversation` only to its interactive `cli` entrypoint, and no deny rule or
    /// `--tools` list removes it; called, it ends the chat while the process lives on refusing input. A guest runs under
    /// an entrypoint of its own, which kcap reads as interactive and Claude as no special host.</summary>
    [Test]
    public async Task A_read_only_launch_runs_under_an_entrypoint_that_offers_no_end_conversation() {
        var env = NewLauncher().BuildArgs(Context(AgentPostures.ReadOnly)).Env;

        await Assert.That(env!["CLAUDE_CODE_ENTRYPOINT"]).IsEqualTo("kcap-guest");
    }

    /// <summary>The claude.ai connectors and an IDE connection are tool sources of their own: the guest's environment turns
    /// both off.</summary>
    [Test]
    public async Task A_read_only_launch_turns_off_claude_ai_connectors_and_the_ide() {
        var env = NewLauncher().BuildArgs(Context(AgentPostures.ReadOnly)).Env;

        await Assert.That(env).IsNotNull();
        await Assert.That(env!["ENABLE_CLAUDEAI_MCP_SERVERS"]).IsEqualTo("false");
        await Assert.That(env["CLAUDE_CODE_AUTO_CONNECT_IDE"]).IsEqualTo("false");
    }

    /// <summary>A main or solo launch keeps everything the user set up.</summary>
    [Test]
    public async Task A_writing_launch_keeps_chrome_connectors_and_the_ide() {
        var launch = NewLauncher().BuildArgs(Context(AgentPostures.Write));

        await Assert.That(launch.Args).DoesNotContain("--no-chrome");
        await Assert.That(launch.Args.Any(a => a.Contains("mcp__claude-in-chrome", StringComparison.Ordinal))).IsFalse();
        await Assert.That(launch.Env).IsNull();
    }

    [Test]
    public async Task A_read_only_launch_denies_every_writing_tool() {
        var denied = ValueAfter(Args(AgentPostures.ReadOnly), "--disallowedTools")!.Split(',');

        await Assert.That(denied).Contains("Edit").And.Contains("Write").And.Contains("MultiEdit")
            .And.Contains("NotebookEdit").And.Contains("Bash").And.Contains("Agent");
    }

    [Test]
    public async Task A_read_only_launch_offers_only_the_reading_built_ins() {
        var args = Args(AgentPostures.ReadOnly);

        await Assert.That(args.Count(a => a == "--tools")).IsEqualTo(1);
        await Assert.That(ValueAfter(args, "--tools")!.Split(',')).IsEquivalentTo(["Read", "Grep", "Glob"]);
    }

    [Test]
    [Arguments(null)]
    [Arguments("manual")]
    [Arguments("bypassPermissions")]
    [Arguments("acceptEdits")]
    [Arguments("auto")]
    public async Task A_read_only_launch_never_loosens_permissions(string? requested) {
        var args = Args(AgentPostures.ReadOnly, requested);

        await Assert.That(ValuesAfter(args, "--permission-mode")).IsEquivalentTo(["dontAsk"]);
    }

    /// <summary>A guest's reads outside its tree are refused, not asked: no prompt from a guest may reach the owner.
    /// `dontAsk` denies whatever would prompt; the reserved server's tools stay allowed. A Claude whose help does not
    /// list it keeps `manual`, which asks.</summary>
    [Test]
    [Arguments(Help2_1_309, "dontAsk")]
    [Arguments(HelpWithNoChrome, "manual")]
    [Arguments(null, "manual")]
    public async Task A_read_only_launch_refuses_what_would_ask_where_claude_can(string? help, string mode) {
        var args = NewLauncher(help).BuildArgs(Context(AgentPostures.ReadOnly)).Args;

        await Assert.That(ValuesAfter(args, "--permission-mode")).IsEquivalentTo([mode]);
    }

    [Test]
    public async Task A_read_only_launch_keeps_the_reserved_tools_allowed() {
        var allowed = ValueAfter(Args(AgentPostures.ReadOnly), "--allowedTools")!.Split(',');

        await Assert.That(allowed).IsEquivalentTo([
            $"mcp__{Server.ServerId}__{ContextServerWire.ReadLog}", $"mcp__{Server.ServerId}__{ContextServerWire.PostReply}",
        ]);
    }

    [Test]
    public async Task A_read_only_launch_loads_only_the_reserved_server() {
        var args = Args(AgentPostures.ReadOnly);

        await Assert.That(args).Contains("--strict-mcp-config");
        await Assert.That(ValuesAfter(args, "--mcp-config")).IsEquivalentTo([Server.ConfigPath]);

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Server.ConfigPath));
        await Assert.That(doc.RootElement.GetProperty("mcpServers").EnumerateObject().Select(p => p.Name).ToArray())
            .IsEquivalentTo([Server.ServerId]);
    }

    /// Strict mode without a config file of its own would still load none, but an explicit empty map leaves no doubt.
    [Test]
    public async Task A_read_only_launch_without_the_reserved_server_loads_none() {
        var args = Args(AgentPostures.ReadOnly, contextServer: false);

        await Assert.That(args).Contains("--strict-mcp-config");
        await Assert.That(ValuesAfter(args, "--mcp-config")).IsEquivalentTo(["""{"mcpServers":{}}"""]);
        await Assert.That(args).DoesNotContain("--allowedTools");
    }

    [Test]
    public async Task A_write_launch_is_unchanged() {
        var write   = Args(posture: null, "bypassPermissions");
        var written = Args(AgentPostures.Write, "bypassPermissions");

        await Assert.That(written).IsEquivalentTo(write);
        await Assert.That(write).DoesNotContain("--strict-mcp-config");
        await Assert.That(write).DoesNotContain("--tools");
        await Assert.That(write).DoesNotContain("--disallowedTools");
        await Assert.That(ValueAfter(write, "--permission-mode")).IsEqualTo("bypassPermissions");
    }

    /// The posture reaches the launcher from the runtime start, so a resume at the recorded posture is read-only too.
    [Test]
    public async Task The_runtime_launches_at_its_start_posture() {
        var pty     = new SpyPtyProcessFactory();
        var factory = new PtyHostedAgentRuntimeFactory(NewLauncher(), pty, NullLogger<PtyHostedAgentRuntimeFactory>.Instance, TimeProvider.System, Home);
        var start = await factory.StartAsync(new RuntimeStartContext(
            AgentId: "guest-1", Vendor: "claude", SourceRepoPath: Worktree, Worktree: new WorktreeInfo(Worktree, "wt", Worktree),
            Prompt: null, Model: null, Effort: null, Tools: null, IsReview: false, IsReviewFlow: false, Review: null,
            Cols: 120, Rows: 40, ServerUrl: "", DaemonBridgeUrl: null, CapacitorPath: OwnKcap,
            ResumeSessionId: "0b6e4a0e-3f5d-4c1e-9d55-0c3b1c1f2a77", ContextServer: Server) {
            PermissionMode = "bypassPermissions", Posture = AgentPostures.ReadOnly,
        }, CancellationToken.None);
        await start.Runtime.DisposeAsync();

        await Assert.That(pty.LastArgs!).Contains("--strict-mcp-config");
        await Assert.That(ValueAfter(pty.LastArgs!, "--permission-mode")).IsEqualTo("dontAsk");
        await Assert.That(ValueAfter(pty.LastArgs!, "--resume")).IsEqualTo("0b6e4a0e-3f5d-4c1e-9d55-0c3b1c1f2a77");
    }

    [Test]
    public async Task Claude_enforces_read_only_at_launch_only() {
        IHostedAgentRuntimeFactory factory = new PtyHostedAgentRuntimeFactory(NewLauncher(), new SpyPtyProcessFactory(),
            NullLogger<PtyHostedAgentRuntimeFactory>.Instance, TimeProvider.System, Home);

        await Assert.That(factory.PostureEnforcement).IsEqualTo(new AgentPostureEnforcement(EnforcesReadOnly: true, AppliesLive: false));
    }
}
