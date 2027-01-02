using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Commands;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Cli.Daemon.Harness.Claude;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions.Enums;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Claude;

public class ClaudeLauncherReviewFlowTests {
    [TempHome] public required TempHome Home { get; init; }

    /// With <paramref name="hooksWired"/>, the kcap plugin is enabled and not yet installed, as on a machine that has
    /// never started Claude: its hooks count as wired.
    ClaudeLauncher NewLauncher(string? serverUrl = null, string capacitorPath = "kcap", bool hooksWired = true) {
        if (hooksWired) {
            var settings = TestHarnesses.Under(Home).Of<ClaudeHarness>().Paths.UserSettings;
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            File.WriteAllText(settings, """{ "enabledPlugins": { "kcap@kcap": true } }""");
        }

        return new(new DaemonConfig { ClaudePath = "claude", ServerUrl = serverUrl ?? "", CapacitorPath = capacitorPath },
            TestHarnesses.Under(Home), NullLogger<ClaudeLauncher>.Instance);
    }

    static LauncherContext NewCtx(bool isReviewFlow, string? prompt = "review this", string model = "sonnet") =>
        new(
            AgentId:       "a-1",
            SourceRepoPath:"/tmp/repo",
            Worktree:      new WorktreeInfo(Path: "/tmp/wt", Branch: "wt-branch", SourceRepo: "/tmp/repo"),
            Prompt:        prompt,
            Model:         model,
            Effort:        null,
            Tools:         null,
            IsReview:      false,
            IsReviewFlow:  isReviewFlow,
            Review:        null,
            ReviewLaunch:  null
        );

    static LauncherContext NewReviewCtx(string model) {
        var mcp = new ReviewLaunchBuilder.ReviewMcpServer(
            Command: "/opt/kcap",
            Args: ["mcp", "review", "--owner", "acme", "--repo", "widgets", "--pr", "42"],
            Env: new Dictionary<string, string> { ["KCAP_URL"] = "https://srv" });

        return new(
            AgentId: "a-rev",
            SourceRepoPath: "/tmp/repo",
            Worktree: new WorktreeInfo(Path: "/tmp/wt", Branch: "wt-branch", SourceRepo: "/tmp/repo"),
            Prompt: "Review PR acme/widgets#42",
            Model: model,
            Effort: null,
            Tools: null,
            IsReview: true,
            IsReviewFlow: false,
            Review: new ReviewLaunchInfo("acme", "widgets", 42),
            ReviewLaunch: new ReviewLaunchBuilder.ReviewLaunch(McpConfigPath: null, SystemPrompt: "not for hosted agents", Mcp: mcp));
    }

    [Test]
    public async Task Review_flow_launch_runs_in_auto_mode() {
        var args = NewLauncher().BuildArgs(NewCtx(isReviewFlow: true)).Args;

        await Assert.That(args).Contains("--permission-mode");
        var i = Array.IndexOf(args, "--permission-mode");
        await Assert.That(args[i + 1]).IsEqualTo("auto");
    }

    /// <summary>Only kcap's permission hook answers an unattended prompt, so without it the reviewer must
    /// not be put in a mode that can prompt. That mode honours a blanket allow rule the checkout under
    /// review could carry, so the write/execute surface is denied outright.</summary>
    [Test]
    public async Task Review_flow_launch_without_kcap_hooks_runs_read_only_in_dont_ask_mode() {
        var args = NewLauncher(hooksWired: false).BuildArgs(NewCtx(isReviewFlow: true)).Args;

        await Assert.That(args[Array.IndexOf(args, "--permission-mode") + 1]).IsEqualTo("dontAsk");
        await Assert.That(args[Array.IndexOf(args, "--disallowedTools") + 1]).IsEqualTo("Agent,Edit,MultiEdit,Write,NotebookEdit,Bash,PowerShell");
        await Assert.That(args).Contains("--allowedTools");
    }

    /// <summary>Auto mode still prompts once its classifier gives up, so a sprayed Enter could answer
    /// a permission prompt.</summary>
    [Test]
    public async Task Review_flow_launch_keeps_approval_prompts() {
        var ctx = NewCtx(isReviewFlow: true) with { Work = WorkLocation.OwnedWorktree };

        await Assert.That(((IHostedAgentLauncher)NewLauncher()).DisablesApprovalPrompts(ctx)).IsFalse();
    }

    [Test]
    public async Task Review_flow_launch_allows_the_result_channel_tools_outright() {
        var args = NewLauncher().BuildArgs(NewCtx(isReviewFlow: true)).Args;

        var i = Array.IndexOf(args, "--allowedTools");
        await Assert.That(i).IsGreaterThanOrEqualTo(0);
        await Assert.That(args[i + 1])
            .IsEqualTo("mcp__kcap-flow-result__send_flow_message,mcp__kcap-flow-result__submit_review_result");
    }

    [Test]
    public async Task Review_flow_launch_allows_the_read_tools_of_allowlisted_servers_only() {
        var ctx  = NewCtx(isReviewFlow: true) with { McpAllowlist = ["kcap-sessions", "kcap-flows", "not-a-server"] };
        var args = NewLauncher().BuildArgs(ctx).Args;

        var allowed = args[Array.IndexOf(args, "--allowedTools") + 1].Split(',');

        await Assert.That(allowed).Contains("mcp__kcap-flow-result__submit_review_result");
        await Assert.That(allowed).Contains("mcp__kcap-work__search_sessions");
        await Assert.That(allowed.Count(t => t.StartsWith("mcp__kcap-work__", StringComparison.Ordinal)))
            .IsEqualTo(KcapMcpRegistry.ReviewFlowUnattendedSafeTools["kcap-work"].Count);
        await Assert.That(allowed.Any(t => t.Contains("kcap-flows", StringComparison.Ordinal))).IsFalse();
        await Assert.That(allowed.Any(t => t.Contains("not-a-server", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task Review_flow_launch_without_server_url_loads_no_mcp_servers() {
        var args = NewLauncher().BuildArgs(NewCtx(isReviewFlow: true)).Args;

        await Assert.That(args).Contains("--strict-mcp-config");
        var cfgIndex = Array.IndexOf(args, "--mcp-config");
        var parsed   = JsonNode.Parse(args[cfgIndex + 1])!.AsObject();
        await Assert.That(parsed["mcpServers"]!.AsObject().Count).IsEqualTo(0);
    }

    [Test]
    public async Task Review_flow_launch_loads_exactly_the_flow_result_server() {
        var args = NewLauncher(serverUrl: "https://t.example", capacitorPath: "/opt/kcap").BuildArgs(NewCtx(isReviewFlow: true)).Args;

        await Assert.That(args).Contains("--strict-mcp-config");
        var cfgIndex = Array.IndexOf(args, "--mcp-config");
        var servers  = JsonNode.Parse(args[cfgIndex + 1])!.AsObject()["mcpServers"]!.AsObject();

        await Assert.That(servers.Count).IsEqualTo(1);
        var flowResult = servers["kcap-flow-result"]!.AsObject();
        await Assert.That(flowResult["command"]!.GetValue<string>()).IsEqualTo("/opt/kcap");
        await Assert.That(flowResult["args"]![0]!.GetValue<string>()).IsEqualTo("mcp");
        await Assert.That(flowResult["args"]![1]!.GetValue<string>()).IsEqualTo("flow-result");
        await Assert.That(flowResult["env"]!["KCAP_URL"]!.GetValue<string>()).IsEqualTo("https://t.example");
        await Assert.That(flowResult["env"]!["KCAP_FLOW_AGENT_ID"]!.GetValue<string>()).IsEqualTo("a-1");
    }

    [Test]
    public async Task Review_flow_launch_disallows_the_agent_subagent_tool() {
        // Subagents don't inherit --mcp-config, so a spawned Agent could re-read ambient
        // MCP (incl. user-scoped kcap-flows) and recursively start a flow. Block it.
        var args = NewLauncher().BuildArgs(NewCtx(isReviewFlow: true)).Args;

        await Assert.That(args).Contains("--disallowedTools");
        var i = Array.IndexOf(args, "--disallowedTools");
        await Assert.That(args[i + 1]).IsEqualTo("Agent");
    }

    [Test]
    public async Task Review_flow_launch_still_passes_model_and_prompt() {
        var args = NewLauncher().BuildArgs(NewCtx(isReviewFlow: true, prompt: "the prompt", model: "opus")).Args;

        await Assert.That(args).Contains("--model");
        await Assert.That(args).Contains("opus");
        await Assert.That(args).Contains("--");
        await Assert.That(args[^1]).IsEqualTo("the prompt");
    }

    [Test]
    public async Task Interactive_launch_without_a_mode_passes_no_mode_or_strict_mcp() {
        var args = NewLauncher().BuildArgs(NewCtx(isReviewFlow: false)).Args;

        await Assert.That(args).DoesNotContain("--permission-mode");
        await Assert.That(args).DoesNotContain("--strict-mcp-config");
        await Assert.That(args).DoesNotContain("--mcp-config");
        await Assert.That(args).DoesNotContain("--disallowedTools");
        await Assert.That(args).DoesNotContain("--allowedTools");
    }

    [Test]
    public async Task Claude_launcher_supports_unattended() {
        await Assert.That(NewLauncher().SupportsUnattended).IsTrue();
    }

    // === Required bugfix: "default" model sentinel must never reach the real `claude` binary ===
    // Mirrors CodexLauncher.AddModelArg's existing sentinel check. Every catalog reviewer vendor
    // override necessarily carries this sentinel (there is no model-override mechanism yet), so
    // this fix is load-bearing the moment a review flow ever launches Claude.

    [Test]
    [Arguments("default")]
    [Arguments("Default")]
    [Arguments("DEFAULT")]
    public async Task Review_flow_launch_omits_model_when_default_sentinel(string model) {
        var args = NewLauncher().BuildArgs(NewCtx(isReviewFlow: true, model: model)).Args;

        await Assert.That(args).DoesNotContain("--model");
        await Assert.That(args).DoesNotContain(model);
    }

    [Test]
    public async Task Review_flow_launch_still_emits_model_when_concrete() {
        var args = NewLauncher().BuildArgs(NewCtx(isReviewFlow: true, model: "claude-sonnet-4-5")).Args;

        await Assert.That(args).Contains("--model");
        var i = Array.IndexOf(args, "--model");
        await Assert.That(args[i + 1]).IsEqualTo("claude-sonnet-4-5");
    }

    [Test]
    [Arguments("default")]
    [Arguments("Default")]
    [Arguments("DEFAULT")]
    public async Task Review_detail_launch_omits_model_when_default_sentinel(string model) {
        var args = NewLauncher().BuildArgs(NewReviewCtx(model)).Args;

        await Assert.That(args).DoesNotContain("--model");
        await Assert.That(args).DoesNotContain(model);
    }

    [Test]
    public async Task Review_detail_launch_runs_in_auto_mode_with_the_review_tools_allowed() {
        var args = NewLauncher().BuildArgs(NewReviewCtx("claude-sonnet-4-5")).Args;

        await Assert.That(args[Array.IndexOf(args, "--permission-mode") + 1]).IsEqualTo("auto");

        var allowed = args[Array.IndexOf(args, "--allowedTools") + 1].Split(',');
        await Assert.That(allowed).Contains("mcp__kcap-review__get_pr_summary");
        await Assert.That(allowed).IsEquivalentTo([.. KcapMcpRegistry.PrReviewTools.Select(tool => $"mcp__kcap-review__{tool}")]);
    }

    /// <summary>Claude acts on its first message, not on a system prompt: a review given its task
    /// any other way sits at an empty prompt.</summary>
    [Test]
    public async Task Review_detail_launch_passes_the_task_as_the_first_message() {
        var args = NewLauncher().BuildArgs(NewReviewCtx("claude-sonnet-4-5")).Args;

        await Assert.That(args[^2..]).IsEquivalentTo(["--", "Review PR acme/widgets#42"]);
        await Assert.That(args).DoesNotContain("--system-prompt");
        await Assert.That(args).DoesNotContain("not for hosted agents");
    }

    [Test]
    public async Task Review_detail_launch_still_emits_model_when_concrete() {
        var args = NewLauncher().BuildArgs(NewReviewCtx("claude-sonnet-4-5")).Args;

        await Assert.That(args).Contains("--model");
        var i = Array.IndexOf(args, "--model");
        await Assert.That(args[i + 1]).IsEqualTo("claude-sonnet-4-5");
    }

    // === D-c: definition MCP allowlist materialization ===

    [Test]
    public async Task ReviewFlow_with_allowlist_merges_servers_into_mcp_config() {
        var ctx = NewCtx(isReviewFlow: true) with { McpAllowlist = ["kcap-sessions"] };
        var args = NewLauncher(serverUrl: "https://t.example", capacitorPath: "/opt/kcap").BuildArgs(ctx).Args;

        await Assert.That(args).Contains("--strict-mcp-config");
        await Assert.That(args).Contains("--disallowedTools");
        var dIdx = Array.IndexOf(args, "--disallowedTools");
        await Assert.That(args[dIdx + 1]).IsEqualTo("Agent");

        var cfgIndex = Array.IndexOf(args, "--mcp-config");
        var servers  = JsonNode.Parse(args[cfgIndex + 1])!.AsObject()["mcpServers"]!.AsObject();

        await Assert.That(servers.Count).IsEqualTo(2);

        var flowResult = servers["kcap-flow-result"]!.AsObject();
        await Assert.That(flowResult["env"]!["KCAP_FLOW_AGENT_ID"]!.GetValue<string>()).IsEqualTo("a-1");

        var sessions = servers["kcap-work"]!.AsObject();
        await Assert.That(sessions["command"]!.GetValue<string>()).IsEqualTo("/opt/kcap");
        await Assert.That(sessions["args"]!.AsArray().Select(a => (string)a!))
            .IsEquivalentTo(["mcp", "--toolsets", "workitems,plans,sessions,review,handoff,analytics", "--read-only"]);
        await Assert.That(sessions["env"]!["KCAP_URL"]!.GetValue<string>()).IsEqualTo("https://t.example");
        await Assert.That(sessions["env"]!.AsObject().ContainsKey("KCAP_FLOW_AGENT_ID")).IsFalse();
    }

    /// <summary>A stored definition names the servers of its day. It gets the tools it asked for and no more, and nothing
    /// that changes the work record.</summary>
    [Test]
    [Arguments(new[] { "kcap-pages" }, "kcap-sharing", "mcp --toolsets pages")]
    [Arguments(new[] { "kcap-sharing" }, "kcap-sharing", "mcp --toolsets sharing")]
    [Arguments(new[] { "kcap-pass", "kcap-pages" }, "kcap-sharing", "mcp --toolsets pages,pass")]
    [Arguments(new[] { "kcap-memory" }, "kcap-knowledge", "mcp --toolsets memory")]
    [Arguments(new[] { "kcap-knowledge" }, "kcap-knowledge", "mcp --toolsets knowledge")]
    [Arguments(new[] { "kcap-review", "kcap-sessions" }, "kcap-work", "mcp --toolsets workitems,plans,sessions,review,handoff,analytics --read-only")]
    public async Task ReviewFlow_allowlist_of_old_names_launches_one_server_with_their_tools(string[] allowlist, string server, string launch) {
        var args    = NewLauncher(serverUrl: "https://t.example", capacitorPath: "/opt/kcap").BuildArgs(NewCtx(isReviewFlow: true) with { McpAllowlist = allowlist }).Args;
        var servers = JsonNode.Parse(args[Array.IndexOf(args, "--mcp-config") + 1])!["mcpServers"]!.AsObject();

        await Assert.That(servers.Select(s => s.Key)).IsEquivalentTo(["kcap-flow-result", server]);
        await Assert.That(string.Join(' ', servers[server]!["args"]!.AsArray().Select(a => (string)a!))).IsEqualTo(launch);
    }

    [Test]
    public async Task ReviewFlow_allowlist_strips_flow_starting_server_any_case() {
        var ctx = NewCtx(isReviewFlow: true) with { McpAllowlist = ["KCAP-Flows", "kcap-sessions"] };
        var args = NewLauncher(serverUrl: "https://t.example", capacitorPath: "/opt/kcap").BuildArgs(ctx).Args;

        var cfgIndex = Array.IndexOf(args, "--mcp-config");
        var servers  = JsonNode.Parse(args[cfgIndex + 1])!.AsObject()["mcpServers"]!.AsObject();

        await Assert.That(servers.Count).IsEqualTo(2);
        await Assert.That(servers.ContainsKey("kcap-flow-result")).IsTrue();
        await Assert.That(servers.ContainsKey("kcap-work")).IsTrue();
        await Assert.That(servers.ContainsKey("kcap-flows")).IsFalse();
    }

    [Test]
    public async Task ReviewFlow_allowlist_skips_unknown_names() {
        var ctxWithAllowlist = NewCtx(isReviewFlow: true) with { McpAllowlist = ["not-a-server"] };
        var ctxWithout       = NewCtx(isReviewFlow: true);
        var launcher         = NewLauncher(serverUrl: "https://t.example", capacitorPath: "/opt/kcap");

        var argsWithAllowlist = launcher.BuildArgs(ctxWithAllowlist).Args;
        var argsWithout       = launcher.BuildArgs(ctxWithout).Args;

        var cfgIndexWith    = Array.IndexOf(argsWithAllowlist, "--mcp-config");
        var cfgIndexWithout = Array.IndexOf(argsWithout, "--mcp-config");

        await Assert.That(argsWithAllowlist[cfgIndexWith + 1]).IsEqualTo(argsWithout[cfgIndexWithout + 1]);
    }

    [Test]
    public async Task ReviewFlow_without_allowlist_args_are_exact() {
        var args = NewLauncher(serverUrl: "https://t.example", capacitorPath: "/opt/kcap")
            .BuildArgs(NewCtx(isReviewFlow: true)).Args;

        const string expectedMcpConfig =
            """{"mcpServers":{"kcap-flow-result":{"command":"/opt/kcap","args":["mcp","flow-result"],"env":{"KCAP_URL":"https://t.example","KCAP_FLOW_AGENT_ID":"a-1"}}}}""";

        string[] expected = [
            "--permission-mode", "auto",
            "--strict-mcp-config",
            "--mcp-config", expectedMcpConfig,
            "--allowedTools", "mcp__kcap-flow-result__send_flow_message,mcp__kcap-flow-result__submit_review_result",
            "--disallowedTools", "Agent",
            "--model", "sonnet",
            "--", "review this"
        ];

        await Assert.That(args).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    [Test]
    public async Task ReviewFlow_allowlist_with_null_element_skips_it_without_throwing() {
        // A wire-deserialized allowlist can contain a null element (e.g. a malformed JSON
        // array entry). It must flow through the existing unknown-name skip path rather
        // than throw a NullReferenceException out of the launch path.
        var ctx = NewCtx(isReviewFlow: true) with { McpAllowlist = [null!, "kcap-sessions"] };

        var args = NewLauncher(serverUrl: "https://t.example", capacitorPath: "/opt/kcap").BuildArgs(ctx).Args;

        var cfgIndex = Array.IndexOf(args, "--mcp-config");
        var servers  = JsonNode.Parse(args[cfgIndex + 1])!.AsObject()["mcpServers"]!.AsObject();

        await Assert.That(servers.Count).IsEqualTo(2);
        await Assert.That(servers.ContainsKey("kcap-flow-result")).IsTrue();
        await Assert.That(servers.ContainsKey("kcap-work")).IsTrue();
    }

    [Test]
    public async Task ReviewFlow_empty_allowlist_args_byte_identical_to_null_allowlist() {
        var launcher = NewLauncher(serverUrl: "https://t.example", capacitorPath: "/opt/kcap");

        var argsNull  = launcher.BuildArgs(NewCtx(isReviewFlow: true) with { McpAllowlist = null }).Args;
        var argsEmpty = launcher.BuildArgs(NewCtx(isReviewFlow: true) with { McpAllowlist = [] }).Args;

        await Assert.That(argsEmpty).IsEquivalentTo(argsNull, CollectionOrdering.Matching);
    }

    // === Read-only argv for a borrowed reviewer ===

    [Test]
    public async Task Review_flow_borrowed_cwd_denies_write_and_exec_tools_instead_of_a_mode() {
        // A borrowed reviewer runs in the user's REAL checkout — auto mode would let its
        // classifier approve writes there. Use an explicit deny-list instead of --permission-mode
        // plan (which reshapes tool use, incl. the injected flow-result MCP tool).
        var ctx  = NewCtx(isReviewFlow: true) with { Work = WorkLocation.BorrowedCwd };
        var args = NewLauncher().BuildArgs(ctx).Args;

        await Assert.That(args).DoesNotContain("--permission-mode");
        await Assert.That(args).DoesNotContain("plan");

        await Assert.That(args).Contains("--disallowedTools");
        var i      = Array.IndexOf(args, "--disallowedTools");
        var denied = args[i + 1];

        foreach (var tool in new[] { "Agent", "Edit", "MultiEdit", "Write", "NotebookEdit", "Bash" }) {
            await Assert.That(denied).Contains(tool);
        }

        await Assert.That(args).Contains("--strict-mcp-config");
        await Assert.That(args).Contains("--mcp-config");
    }

    [Test]
    public async Task Review_flow_borrowed_cwd_is_rejected_before_launcher_writes() {
        var ctx = NewCtx(isReviewFlow: true) with { Work = WorkLocation.BorrowedCwd };

        var ex = Assert.Throws<InvalidOperationException>(() => NewLauncher().Prepare(ctx));

        await Assert.That(ex.Message).Contains("owned review worktree");
    }

    [Test]
    public async Task Review_flow_owned_worktree_args_are_exact() {
        var ctx  = NewCtx(isReviewFlow: true) with { Work = WorkLocation.OwnedWorktree };
        var args = NewLauncher(serverUrl: "https://t.example", capacitorPath: "/opt/kcap").BuildArgs(ctx).Args;

        const string expectedMcpConfig =
            """{"mcpServers":{"kcap-flow-result":{"command":"/opt/kcap","args":["mcp","flow-result"],"env":{"KCAP_URL":"https://t.example","KCAP_FLOW_AGENT_ID":"a-1"}}}}""";

        string[] expected = [
            "--permission-mode", "auto",
            "--strict-mcp-config",
            "--mcp-config", expectedMcpConfig,
            "--allowedTools", "mcp__kcap-flow-result__send_flow_message,mcp__kcap-flow-result__submit_review_result",
            "--disallowedTools", "Agent",
            "--model", "sonnet",
            "--", "review this"
        ];

        await Assert.That(args).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }
}
