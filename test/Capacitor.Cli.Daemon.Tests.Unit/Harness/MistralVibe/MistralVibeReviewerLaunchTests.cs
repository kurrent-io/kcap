using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Harness.MistralVibe;
using Capacitor.Cli.Daemon.Services;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.MistralVibe;

/// <summary>The Vibe review launch: its gate, the environment that decides its mode and tools, and the
/// kcap tools that environment, the server list and the admission set must all name alike.</summary>
public class MistralVibeReviewerLaunchTests {
    const string InstalledVersion = "3.2.4";

    static readonly Guid ResultId = new("11111111111111111111111111111111");
    static readonly Guid DenyId   = new("22222222222222222222222222222222");
    static readonly Guid AllowId  = new("33333333333333333333333333333333");

    static readonly LaunchIdentity Identity = LaunchIdentity.FromGuids(ResultId, DenyId, AllowId, aliasResultChannel: true);

    [TempDaemonPaths] public required TempDaemonStore Daemons { get; init; }

    DaemonConfig EnabledConfig() {
        var config = new DaemonConfig { Store = Daemons.Store, Name = "test-daemon", DaemonEpoch = "epoch-1", Binaries = TestBinaries.None };
        AcpHostedAgentRuntimeFactory.VersionStoreFor(config, AcpVendorDescriptors.MistralVibe.Vendor).Affirm(InstalledVersion);
        return config;
    }

    static RuntimeStartContext Ctx(bool isReviewFlow, string[]? allowlist = null) =>
        new(AgentId: "agent-1", Vendor: "mistral-vibe", SourceRepoPath: "/repo",
            Worktree: new WorktreeInfo(Path: "/abs/wt", Branch: "b", SourceRepo: "/repo"), Prompt: "",
            Model: null, Effort: null, Tools: null,
            IsReview: false, IsReviewFlow: isReviewFlow, Review: null,
            Cols: 80, Rows: 24, ServerUrl: "http://kcap.test",
            DaemonBridgeUrl: null, CapacitorPath: "/usr/local/bin/kcap") { McpAllowlist = allowlist, LaunchIdentity = Identity };

    System.Diagnostics.ProcessStartInfo Psi(bool isReviewFlow, string[]? allowlist = null, string installed = InstalledVersion) =>
        AcpHostedAgentRuntimeFactory.BuildProcessStartInfo(
            AcpVendorDescriptors.MistralVibe, EnabledConfig(), Ctx(isReviewFlow, allowlist), resolveGeminiVersion: _ => installed);

    static string[] Strings(string json) => [.. JsonNode.Parse(json)!.AsArray().Select(n => n!.GetValue<string>())];

    [Test]
    public async Task A_review_launch_fixes_the_mode_the_agent_and_the_tools() {
        var env = Psi(isReviewFlow: true).Environment;

        await Assert.That(env["VIBE_DEFAULT_APPROVAL_POLICY"]).IsEqualTo("smart-approve");
        await Assert.That(env["VIBE_BYPASS_TOOL_PERMISSIONS"]).IsEqualTo("false");
        await Assert.That(env["VIBE_DEFAULT_AGENT"]).IsEqualTo("default");
        await Assert.That(env["VIBE_ENABLE_SUBAGENTS"]).IsEqualTo("false");
        await Assert.That(Strings(env["VIBE_ENABLED_TOOLS"]!)).IsEquivalentTo([
            "read_file", "grep", "edit", "write_file", "bash", "powershell", "git_bash", "todo", "web_search", "web_fetch",
            "kcap_flow_result_11111111111111111111111111111111_submit_review_result",
            "kcap_flow_result_11111111111111111111111111111111_send_flow_message",
        ]);
        var tools = JsonNode.Parse(env["VIBE_TOOLS"]!)!.AsObject();
        await Assert.That(tools.Where(t => t.Value!["permission"]!.GetValue<string>() == "always").Select(t => t.Key)).IsEquivalentTo([
            "read_file", "grep", "web_fetch",
            "kcap-flow-result-11111111111111111111111111111111_submit_review_result",
            "kcap-flow-result-11111111111111111111111111111111_send_flow_message",
        ]);
    }

    /// <summary>Vibe matches each entry as a pattern against every MCP tool's name too, so a wildcard would let
    /// in the tools of a configured server whose name fits it.</summary>
    [Test]
    public async Task The_tool_list_holds_exact_names_only() =>
        await Assert.That(Strings(Psi(isReviewFlow: true).Environment["VIBE_ENABLED_TOOLS"]!)
            .Where(t => t.AsSpan().IndexOfAny("*?[:") >= 0)).IsEmpty();

    /// <summary>Vibe merges each tool's settings key by key, so a key left out keeps what the user or the
    /// repository set: a shell they allow always, or a pattern that allows everything, would never be judged.</summary>
    [Test]
    [Arguments("bash")]
    [Arguments("powershell")]
    [Arguments("git_bash")]
    public async Task A_shell_command_is_judged_whatever_the_users_settings_allow(string shell) {
        var tool = JsonNode.Parse(Psi(isReviewFlow: true).Environment["VIBE_TOOLS"]!)![shell]!;

        await Assert.That(tool["permission"]!.GetValue<string>()).IsEqualTo("ask");
        var allowed = Strings(tool["allowlist"]!.ToJsonString());
        await Assert.That(allowed).Contains("git diff");
        await Assert.That(allowed.Where(c => c is "git" or "git push" or "python3" or "rm" or "*")).IsEmpty();
        // These only add judgement, so replacing the user's would loosen them.
        await Assert.That(tool["sensitive_patterns"]).IsNull();
        await Assert.That(tool["denylist"]).IsNull();
    }

    [Test]
    [Arguments("read_file",  "always", null)]
    [Arguments("grep",       "always", null)]
    [Arguments("edit",       "ask",    "deny")]
    [Arguments("write_file", "ask",    "deny")]
    public async Task A_file_tool_keeps_no_path_the_user_allowed(string name, string permission, string? outside) {
        var tool = JsonNode.Parse(Psi(isReviewFlow: true).Environment["VIBE_TOOLS"]!)![name]!;

        await Assert.That(tool["permission"]!.GetValue<string>()).IsEqualTo(permission);
        await Assert.That(tool["allowlist"]!.AsArray()).IsEmpty();
        await Assert.That(tool["outside_workdir"]?.GetValue<string>()).IsEqualTo(outside);
    }

    [Test]
    public async Task An_interactive_launch_gets_none_of_it() {
        var env = Psi(isReviewFlow: false).Environment;

        foreach (var key in MistralVibeReviewerLaunch.Environment([], Identity).Keys) {
            await Assert.That(env.TryGetValue(key, out var value) ? value : null).IsEqualTo(Environment.GetEnvironmentVariable(key));
        }
    }

    /// <summary>The tool list, the permissions and the admission set spell one server three ways. Each must
    /// carry every safe tool of every injected server, or a round can end on a refused result.</summary>
    [Test]
    public async Task Every_injected_tool_is_enabled_permitted_and_admitted() {
        AcpMcpServerSpec[] servers = [
            new(Identity.ResultChannelWireName, "kcap", [], []),
            new(Identity.AllowlistWireName("kcap-sessions"), "kcap", [], []),
        ];
        var env      = MistralVibeReviewerLaunch.Environment(servers, Identity);
        var enabled  = Strings(env["VIBE_ENABLED_TOOLS"]);
        var allowed  = JsonNode.Parse(env["VIBE_TOOLS"])!.AsObject();
        var admitted = MistralVibeReviewerLaunch.AdmittedFor(servers, Identity);

        (string Server, string Tool)[] expected = [
            .. KcapMcpRegistry.ReservedResultChannelUnattendedSafeTools.Select(t => ("kcap-flow-result-" + ResultId.ToString("N"), t)),
            .. KcapMcpRegistry.ReviewFlowUnattendedSafeTools["kcap-sessions"].Select(t => ("kcap-sessions-" + AllowId.ToString("N"), t)),
        ];

        foreach (var (server, tool) in expected) {
            var normalized = server.Replace('-', '_');
            await Assert.That(enabled).Contains($"{normalized}_{tool}");
            await Assert.That(allowed.ContainsKey($"{server}_{tool}")).IsTrue();
            await Assert.That(admitted).Contains($"mcp_{normalized}.{tool}");
        }

        await Assert.That(admitted.Count).IsEqualTo(expected.Length);
    }

    /// <summary>A name the launch's identity did not make has no known tools, so it must not be given any.</summary>
    [Test]
    public async Task A_server_this_launch_did_not_name_fails_the_launch() {
        await Assert.That(() => MistralVibeReviewerLaunch.Environment([new("kcap-sessions", "kcap", [], [])], Identity))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("mistral_vibe_reviewer_unknown_server");
    }

    /// <summary>The settings admit tools by name, so a repository must not be able to guess the names.</summary>
    [Test]
    public async Task The_injected_servers_are_named_per_launch() {
        await Assert.That(AcpHostedAgentRuntimeFactory.AliasesResultChannel(AcpVendorDescriptors.MistralVibe)).IsTrue();
    }

    [Test]
    public async Task A_borrowed_checkout_is_not_offered() {
        await Assert.That(AcpVendorDescriptors.MistralVibe.SupportsBorrowedReviewFlow).IsFalse();
    }

    [Test]
    public async Task A_review_launch_below_the_recorded_minimum_is_refused() {
        await Assert.That(() => Psi(isReviewFlow: true, installed: "3.0.1"))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("mistral_vibe_reviewer_version_below_minimum");
    }

    [Test]
    public async Task A_review_launch_is_refused_on_a_daemon_that_disabled_it() {
        var disabled = new DaemonConfig { MistralVibeUnattendedReviewerEnabled = false };

        await Assert.That(() => AcpHostedAgentRuntimeFactory.BuildProcessStartInfo(AcpVendorDescriptors.MistralVibe, disabled, Ctx(isReviewFlow: true)))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("mistral_vibe_unattended_reviewer_disabled");
    }

    /// <summary>The recorded minimum is worth something only if the build that was affirmed is the one that
    /// launches: both names must be the ACP server, whose path the override sets.</summary>
    [Test]
    public async Task The_affirmed_binary_is_the_one_the_daemon_launches() {
        await Assert.That(GatedReviewers.Resolve("mistral-vibe")!.DefaultBinary).IsEqualTo(new DaemonConfig().MistralVibePath);
    }

    [Test]
    public async Task The_gate_probes_the_configured_binary() {
        var probed = new List<string>();
        var config = EnabledConfig();
        config.MistralVibePath = "/opt/vibe/vibe-acp";

        var refusal = AcpHostedAgentRuntimeFactory.ReviewerRefusal(
            AcpVendorDescriptors.MistralVibe, config, path => { probed.Add(path); return InstalledVersion; });

        await Assert.That(refusal).IsNull();
        await Assert.That(probed).IsEquivalentTo(["/opt/vibe/vibe-acp"]);
    }
}
