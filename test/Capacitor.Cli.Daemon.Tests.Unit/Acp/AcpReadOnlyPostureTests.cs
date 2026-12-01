using System.Text.Json;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Core.GroupChats;
using Capacitor.Cli.Core.Policy;
using Capacitor.Cli.Daemon.Acp;
using Capacitor.Cli.Daemon.Services;
using Capacitor.Cli.Daemon.Tests.Unit.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Acp;

/// A read-only ACP agent's request to edit, move, delete, fetch or call an unnamed tool (<c>other</c>), or one naming no
/// kind, is refused before any layer could approve it, its own reserved context tools excepted; a command always reaches
/// a person. A vendor claims the posture only when its launch asks for every
/// write, loads no MCP server of its own and names the server in each frame, and no vendor has proven all three.
public class AcpReadOnlyPostureTests {
    const string Session  = "fc2e09cf-f4b0-4463-9dc1-bda11268896b";
    const string ServerId = "kcap-context-0123456789abcdef0123456789abcdef";

    const string ShellAllowed = """
        version: 1
        rules:
          - match: { kind: shell, command: "git status *" }
            outcome: allow
        """;

    static PolicySnapshot AllowsGitStatus => new("snap-1", [
        new PolicyScopeDocument(PolicyScope.Repo, "/wt/.kcap/approvals.yaml", ShellAllowed,
            PolicyDocumentBinder.Bind(ShellAllowed, PolicyScope.Repo))], false, []);

    static readonly (string Id, string Kind)[] Offered =
        [("allow-once", "allow_once"), ("allow-always", "allow_always"), ("reject-once", "reject_once")];

    static JsonElement Frame(string? kind, (string Id, string Kind)[] options, string title = "Touch") {
        var kindProp = kind is null ? "" : $",\"kind\":\"{kind}\"";
        var opts     = string.Join(",", options.Select(o => $$"""{"optionId":"{{o.Id}}","name":"{{o.Id}}","kind":"{{o.Kind}}"}"""));

        return JsonElement.Parse($$$"""
            {"sessionId":"{{{Session}}}","toolCall":{"toolCallId":"call-1","title":"{{{title}}}"{{{kindProp}}},
             "rawInput":{"command":"git status --short"} },"options":[{{{opts}}}]}
            """);
    }

    sealed class Rig {
        public bool                        Forwarded { get; private set; }
        public List<AcpAutoApprovalNotice> Notices   { get; } = [];
        public AcpInteractionBridge        Bridge    { get; }
        public AcpHostedAgentRuntime?      Runtime   { get; }

        Rig(string posture, string? preset, PolicySnapshot? policy, AcpVendorDescriptor? runtimeOf, bool launchPosture = true) {
            AcpLaunchPermissionPreset? resolved = null;
            if (preset is not null) AcpPermissionPresets.TryResolve(preset, out resolved);

            Task<AcpInteractionDecision> Card(AcpInteractionRequest _, CancellationToken __) {
                Forwarded = true;
                return Task.FromResult(new AcpInteractionDecision("cancel", null, null, null, null, null));
            }

            if (runtimeOf is { } descriptor) {
                var agent = new FakeAcpAgent();
                Runtime = new AcpHostedAgentRuntime(
                    new AcpConnection(agent.ClientWriteStream, agent.ClientReadStream, NullLogger.Instance), new StubAcpProcess(),
                    NullLogger.Instance, TimeProvider.System, "guest-1", Card, vendor: descriptor.Vendor,
                    acpPermissionPreset: resolved, notifyAutoApproval: Notices.Add,
                    launchPosture: launchPosture ? AcpLaunchPosture.For(descriptor, posture) : null);
                Bridge = Runtime.InteractionBridgeForTest!;
                return;
            }

            Bridge = new AcpInteractionBridge(
                requestInteraction: Card, agentId: "guest-1", logger: NullLogger.Instance, time: TimeProvider.System,
                preset: resolved, notifyAutoApproval: Notices.Add, policySnapshot: policy, policyVendor: "cursor",
                contextServerId: ServerId, contextToolName: UnattendedToolAdmitter.Kiro.QualifiedToolName) {
                Posture = posture,
            };
        }

        public static Rig Interactive(string posture, string? preset = AcpPermissionPresets.Auto, PolicySnapshot? policy = null) =>
            new(posture, preset, policy, runtimeOf: null);

        public static Rig Hosted(AcpVendorDescriptor descriptor, string posture, string? preset, bool launchPosture = true) =>
            new(posture, preset, policy: null, descriptor, launchPosture);

        public async Task<string> RequestPermissionAsync(string? kind, (string Id, string Kind)[]? options = null, string title = "Touch") {
            Forwarded = false;
            var outcome = (await Bridge.HandleAsync(
                new AcpRequest(1, "session/request_permission", Frame(kind, options ?? Offered, title)), CancellationToken.None))!.Value
                .GetProperty("outcome");

            return Forwarded                                                     ? "human_card"
                 : outcome.GetProperty("outcome").GetString() == "cancelled"     ? "cancelled"
                 : outcome.GetProperty("optionId").GetString() == "reject-once"  ? "reject_once"
                 : outcome.GetProperty("optionId").GetString() == "allow-once"   ? "approved"
                 :                                                                 outcome.GetRawText();
        }
    }

    [Test]
    [Arguments("edit", "reject_once")]
    [Arguments("delete", "reject_once")]
    [Arguments("move", "reject_once")]
    [Arguments(null, "reject_once")]
    [Arguments("other", "reject_once")]
    [Arguments("fetch", "reject_once")]
    [Arguments("read", "approved")]
    [Arguments("execute", "human_card")]
    [Arguments("switch_mode", "human_card")]
    public async Task A_read_only_agent_is_refused_writes(string? kind, string expected) {
        var rig = Rig.Interactive(AgentPostures.ReadOnly);

        await Assert.That(await rig.RequestPermissionAsync(kind)).IsEqualTo(expected);
    }

    /// A refusal is never a preset's auto-approval, so the server's approval audit does not hear of it.
    [Test]
    public async Task A_preset_never_approves_a_write_under_read_only() {
        var rig = Rig.Interactive(AgentPostures.ReadOnly, AcpPermissionPresets.Edit);

        await Assert.That(await rig.RequestPermissionAsync("edit")).IsEqualTo("reject_once");
        await Assert.That(rig.Notices).IsEmpty();
    }

    [Test]
    public async Task A_refused_write_with_no_reject_option_is_cancelled() {
        var rig = Rig.Interactive(AgentPostures.ReadOnly);

        await Assert.That(await rig.RequestPermissionAsync("edit", [("allow-once", "allow_once")])).IsEqualTo("cancelled");
    }

    [Test]
    public async Task Neither_policy_nor_preset_approves_execute_under_read_only() {
        var readOnly = Rig.Interactive(AgentPostures.ReadOnly, AcpPermissionPresets.Auto, AllowsGitStatus);
        var write    = Rig.Interactive(AgentPostures.Write, AcpPermissionPresets.Auto, AllowsGitStatus);

        await Assert.That(await readOnly.RequestPermissionAsync("execute")).IsEqualTo("human_card");
        await Assert.That(await write.RequestPermissionAsync("execute")).IsEqualTo("approved");
    }

    /// Kiro names no kind on any frame, its reserved server's included, and other vendors file an MCP call as <c>other</c>;
    /// refusing those would leave a guest unable to read or answer.
    [Test]
    [Arguments(null, "read_log")]
    [Arguments(null, "post_reply")]
    [Arguments("other", "read_log")]
    [Arguments("other", "post_reply")]
    public async Task The_reserved_server_stays_reachable_under_read_only(string? kind, string tool) {
        var rig = Rig.Interactive(AgentPostures.ReadOnly, preset: null);

        await Assert.That(await rig.RequestPermissionAsync(kind, title: $"Running: @{ServerId}/{tool}")).IsEqualTo("approved");
    }

    [Test]
    public async Task A_live_change_to_write_lets_the_next_edit_through_the_usual_path() {
        var rig = Rig.Hosted(AcpVendorDescriptors.Cursor, AgentPostures.ReadOnly, AcpPermissionPresets.Edit);
        await using var runtime = rig.Runtime!;
        await Assert.That(await rig.RequestPermissionAsync("edit")).IsEqualTo("reject_once");

        await Assert.That(await runtime.SetPostureAsync(AgentPostures.Write, CancellationToken.None)).IsEqualTo(AgentPostureOutcomes.Applied);
        await Assert.That(await rig.RequestPermissionAsync("edit")).IsEqualTo("approved");
    }

    /// For an enforcing vendor, going read-only live would leave a launch that never asked for its writes, or kept its
    /// own MCP servers.
    [Test]
    public async Task Going_read_only_live_needs_a_relaunch_where_the_vendor_enforces() {
        var descriptor = AcpVendorDescriptors.Grok with { ReadOnlyLaunchMode = [], ExcludesAmbientMcp = true };
        var rig = Rig.Hosted(descriptor, AgentPostures.Write, AcpPermissionPresets.Edit);
        await using var runtime = rig.Runtime!;

        await Assert.That(await runtime.SetPostureAsync(AgentPostures.ReadOnly, CancellationToken.None))
            .IsEqualTo(AgentPostureOutcomes.RelaunchRequired);
        await Assert.That(await rig.RequestPermissionAsync("edit")).IsEqualTo("approved");
    }

    /// A vendor that does not enforce would relaunch into the same process, so the bridge's own refusal, the one arm a
    /// relaunch would add, is switched on live.
    [Test]
    public async Task Going_read_only_live_is_applied_where_the_vendor_does_not_enforce() {
        var rig = Rig.Hosted(AcpVendorDescriptors.Cursor, AgentPostures.Write, AcpPermissionPresets.Edit);
        await using var runtime = rig.Runtime!;

        await Assert.That(await runtime.SetPostureAsync(AgentPostures.ReadOnly, CancellationToken.None))
            .IsEqualTo(AgentPostureOutcomes.Applied);
        await Assert.That(await rig.RequestPermissionAsync("edit")).IsEqualTo("reject_once");
    }

    /// A vendor that does not enforce relaunches into the same process, so a demoted guest made main again writes at once.
    [Test]
    public async Task Going_to_write_live_is_applied_where_the_vendor_does_not_enforce() {
        var rig = Rig.Hosted(AcpVendorDescriptors.Cursor, AgentPostures.ReadOnly, AcpPermissionPresets.Edit);
        await using var runtime = rig.Runtime!;
        await Assert.That(await rig.RequestPermissionAsync("edit")).IsEqualTo("reject_once");

        await Assert.That(await runtime.SetPostureAsync(AgentPostures.Write, CancellationToken.None)).IsEqualTo(AgentPostureOutcomes.Applied);
        await Assert.That(await rig.RequestPermissionAsync("edit")).IsEqualTo("approved");
    }

    /// A runtime that was given no launch posture cannot say what its launch enforces, so it never goes read-only live.
    [Test]
    public async Task A_runtime_without_a_launch_posture_relaunches_to_go_read_only() {
        var rig = Rig.Hosted(AcpVendorDescriptors.Cursor, AgentPostures.Write, AcpPermissionPresets.Edit, launchPosture: false);
        await using var runtime = rig.Runtime!;

        await Assert.That(await runtime.SetPostureAsync(AgentPostures.ReadOnly, CancellationToken.None))
            .IsEqualTo(AgentPostureOutcomes.RelaunchRequired);
        await Assert.That(await rig.RequestPermissionAsync("edit")).IsEqualTo("approved");
    }

    /// A read-only launch that left out the user's MCP servers would keep them from a new main, whether or not the
    /// vendor enforces.
    [Test]
    public async Task Going_to_write_from_an_isolated_launch_of_an_unenforced_vendor_needs_a_relaunch() {
        var descriptor = AcpVendorDescriptors.Cursor with { ExcludesAmbientMcp = true };
        var rig = Rig.Hosted(descriptor, AgentPostures.ReadOnly, AcpPermissionPresets.Edit);
        await using var runtime = rig.Runtime!;

        await Assert.That(descriptor.EnforcesReadOnlyAsks).IsFalse();
        await Assert.That(await runtime.SetPostureAsync(AgentPostures.Write, CancellationToken.None))
            .IsEqualTo(AgentPostureOutcomes.RelaunchRequired);
    }

    /// A launch that loaded none of its own MCP servers would keep them away from a new main.
    [Test]
    public async Task Going_to_write_from_an_isolated_launch_needs_a_relaunch() {
        var descriptor = AcpVendorDescriptors.Grok with { ReadOnlyLaunchMode = [], ExcludesAmbientMcp = true };
        var rig = Rig.Hosted(descriptor, AgentPostures.ReadOnly, AcpPermissionPresets.Edit);
        await using var runtime = rig.Runtime!;

        await Assert.That(await runtime.SetPostureAsync(AgentPostures.Write, CancellationToken.None))
            .IsEqualTo(AgentPostureOutcomes.RelaunchRequired);
        await Assert.That(await rig.RequestPermissionAsync("edit")).IsEqualTo("reject_once");
    }

    static RuntimeStartContext Context(string posture) => new(
        AgentId: "guest-1", Vendor: "cursor", SourceRepoPath: "/wt", Worktree: new WorktreeInfo("/wt", "wt", "/wt"),
        Prompt: null, Model: null, Effort: null, Tools: null, IsReview: false, IsReviewFlow: false, Review: null,
        Cols: 120, Rows: 40, ServerUrl: "", DaemonBridgeUrl: null, CapacitorPath: "kcap") { Posture = posture };

    [Test]
    public async Task A_read_only_launch_is_forced_into_the_asking_mode() {
        var descriptor = AcpVendorDescriptors.Cursor with { ReadOnlyLaunchMode = ["--mode", "ask"] };

        var readOnly = AcpHostedAgentRuntimeFactory.BuildProcessStartInfo(descriptor, new DaemonConfig(), Context(AgentPostures.ReadOnly));
        var write    = AcpHostedAgentRuntimeFactory.BuildProcessStartInfo(descriptor, new DaemonConfig(), Context(AgentPostures.Write));

        await Assert.That(readOnly.ArgumentList.TakeLast(2).ToArray()).IsEquivalentTo(["--mode", "ask"]);
        await Assert.That(write.ArgumentList).DoesNotContain("--mode");
    }

    /// Grok carries its own identity in each frame; Cursor does not.
    [Test]
    [Arguments("grok", true, true, true)]
    [Arguments("grok", false, true, false)]
    [Arguments("grok", true, false, false)]
    [Arguments("cursor", true, true, false)]
    public async Task A_vendor_missing_any_arm_does_not_advertise_ask_read_only(string vendor, bool askingMode, bool excludesMcp, bool enforces) {
        var descriptor = (vendor == "grok" ? AcpVendorDescriptors.Grok : AcpVendorDescriptors.Cursor) with {
            ReadOnlyLaunchMode = askingMode ? [] : null, ExcludesAmbientMcp = excludesMcp,
        };
        IHostedAgentRuntimeFactory factory = new AcpHostedAgentRuntimeFactory(
            descriptor, new DaemonConfig(), NullLoggerFactory.Instance, new CaptureServerConnection(), TimeProvider.System);

        await Assert.That(descriptor.EnforcesReadOnlyAsks).IsEqualTo(enforces);
        await Assert.That(factory.PostureEnforcement.EnforcesReadOnly).IsEqualTo(enforces);
    }

    [Test]
    public async Task No_acp_vendor_claims_ask_read_only() {
        AcpVendorDescriptor[] every = [
            AcpVendorDescriptors.Cursor, AcpVendorDescriptors.Copilot, AcpVendorDescriptors.Kiro, AcpVendorDescriptors.OpenCode,
            AcpVendorDescriptors.Grok, AcpVendorDescriptors.Gemini, AcpVendorDescriptors.MistralVibe,
        ];

        await Assert.That(every.Where(d => d.EnforcesReadOnlyAsks).Select(d => d.Vendor)).IsEmpty();
    }
}
