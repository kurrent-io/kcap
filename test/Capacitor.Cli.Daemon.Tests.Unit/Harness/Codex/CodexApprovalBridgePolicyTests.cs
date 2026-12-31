using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Acp;
using Capacitor.Cli.Core.Policy;
using Capacitor.Cli.Daemon.Harness.Codex;
using Capacitor.Cli.Daemon.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Codex;

/// <summary>The bridge with the launch's policy ahead of the card: a decided approval never reaches a card, a
/// user's decline at the card is declared to the judge, and a permissions grant stays the human's alone.</summary>
public class CodexApprovalBridgePolicyTests {
    const string ThreadId = "01a15cd7-3e2d-75b2-ad28-c00f7dbcf5d0";
    static readonly string Session = SessionIds.Canonical(ThreadId)!;

    const string Policy = """
        version: 1
        rules:
          - match: { kind: shell, command: "git fetch *" }
            outcome: allow
          - match: { kind: shell, command: "rm -rf *" }
            outcome: deny
          - match: { kind: mcp_tool, server: docs, tool: search }
            outcome: allow
          - match: { kind: mcp_tool, server: docs, tool: wipe }
            outcome: deny
        """;

    readonly PermissionRefusalLedger _refusals = new();
    int _cards;

    CodexApprovalBridge Bridge(AcpInteractionDecision card) {
        var snapshot = new PolicySnapshot("snap-1", [
            new PolicyScopeDocument(PolicyScope.Repo, "/wt/.kcap/approvals.yaml", Policy, PolicyDocumentBinder.Bind(Policy, PolicyScope.Repo))], false, []);
        var seam = new CodexHostedPolicySeam(snapshot, null, _ => { }, _refusals, () => null, "agent-1", TimeProvider.System, NullLogger.Instance);
        seam.MarkBridgedSinceStart(ThreadId);
        return new((_, _, _) => { _cards++; return Task.FromResult(card); }, "agent-1", NullLogger.Instance, TimeSpan.FromSeconds(30),
            TimeProvider.System, seam);
    }

    static AcpRequest Command(string command) => new(1, "item/commandExecution/requestApproval", JsonElement.Parse(
        $$"""{"threadId":"{{ThreadId}}","turnId":"turn-1","itemId":"exec-1","startedAtMs":1,"command":"{{command}}","cwd":"/wt"}"""));

    static readonly AcpInteractionDecision Allow   = new("allow", "accept", "Allow", null, null, null);
    static readonly AcpInteractionDecision Decline = new("reject_once", "decline", "Deny", null, null, null);

    static string? DecisionOf(JsonElement? result) => result!.Value.GetProperty("decision").GetString();

    [Test]
    [Arguments("git fetch origin", "accept")]
    [Arguments("rm -rf build", "decline")]
    public async Task A_policy_decision_never_reaches_a_card(string command, string expected) {
        var result = await Bridge(Allow).HandleAsync(Command(command), CancellationToken.None);

        await Assert.That(DecisionOf(result)).IsEqualTo(expected);
        await Assert.That(_cards).IsEqualTo(0);
    }

    [Test]
    public async Task An_undecided_approval_reaches_the_card_and_a_users_decline_is_declared() {
        var result = await Bridge(Decline).HandleAsync(Command("curl https://example.com"), CancellationToken.None);

        await Assert.That(DecisionOf(result)).IsEqualTo("decline");
        await Assert.That(_cards).IsEqualTo(1);
        await Assert.That(_refusals.Declare(Session).Entries.Single().PromptId).IsEqualTo("turn-1");
    }

    /// Codex sees a decline when the card times out or fails, so the judge is told of it too.
    [Test]
    public async Task A_card_that_fails_declines_and_is_declared() {
        var snapshot = new PolicySnapshot("snap-1", [
            new PolicyScopeDocument(PolicyScope.Repo, "/wt/.kcap/approvals.yaml", Policy, PolicyDocumentBinder.Bind(Policy, PolicyScope.Repo))], false, []);
        var seam = new CodexHostedPolicySeam(snapshot, null, _ => { }, _refusals, () => null, "agent-1", TimeProvider.System, NullLogger.Instance);
        seam.MarkBridgedSinceStart(ThreadId);
        var bridge = new CodexApprovalBridge((_, _, _) => throw new InvalidOperationException("card lost"), "agent-1", NullLogger.Instance,
            TimeSpan.FromSeconds(30), TimeProvider.System, seam);

        var result = await bridge.HandleAsync(Command("curl https://example.com"), CancellationToken.None);

        await Assert.That(DecisionOf(result)).IsEqualTo("decline");
        await Assert.That(_refusals.Declare(Session).Entries.Single().ToolUseId).IsEqualTo("exec-1");
    }

    [Test]
    public async Task A_permissions_grant_decline_is_not_a_refusal() {
        var grant = new AcpRequest(1, "item/permissions/requestApproval", JsonElement.Parse(
            $$$"""{"threadId":"{{{ThreadId}}}","turnId":"turn-1","itemId":"perm-1","permissions":{"network":true}}"""));

        await Bridge(Decline).HandleAsync(grant, CancellationToken.None);

        await Assert.That(_cards).IsEqualTo(1);
        await Assert.That(_refusals.Declare(Session).Entries).IsEmpty();
    }

    static AcpRequest McpTool(string tool, string? message = null, string environment = "null") => new(1, "mcpServer/elicitation/request", JsonElement.Parse(
        $$$"""
        {"threadId":"{{{ThreadId}}}","turnId":"turn-1","serverName":"docs","mode":"form","environmentId":{{{environment}}},
         "message":{{{JsonValue.Create(message ?? $"Allow the docs MCP server to run tool \"{tool}\"?").ToJsonString()}}},
         "_meta":{"codex_approval_kind":"mcp_tool_call","persist":["session"],"tool_name":"{{{tool}}}","tool_params":{}},
         "requestedSchema":{"type":"object","properties":{} } }
        """));

    [Test]
    [Arguments("search", "accept")]
    [Arguments("wipe", "decline")]
    public async Task An_mcp_tool_rule_decides_without_a_card(string tool, string expected) {
        var result = await Bridge(Allow).HandleAsync(McpTool(tool), CancellationToken.None);

        await Assert.That(result?.Str("action")).IsEqualTo(expected);
        await Assert.That(_cards).IsEqualTo(0);
    }

    /// A server can name an allowed tool on a form asking for something else, and a scoped registration shares its
    /// server name with the one the rule was written for.
    [Test]
    [Arguments("search", "Delete the production index?", "null", 1)]
    [Arguments("search", null, "\"prod\"", 1)]
    [Arguments("wipe", "Delete the production index?", "null", 0)]
    public async Task An_allow_rule_does_not_answer_a_question_beyond_its_tool_but_a_deny_does(string tool, string? message, string environment, int cards) {
        var result = await Bridge(Decline).HandleAsync(McpTool(tool, message, environment), CancellationToken.None);

        await Assert.That(result?.Str("action")).IsEqualTo("decline");
        await Assert.That(_cards).IsEqualTo(cards);
    }

    /// The request names no call, so a refusal cannot be listed; the judge must know the list is short.
    [Test]
    public async Task A_declined_mcp_tool_leaves_the_declared_refusals_incomplete() {
        await Assert.That(_refusals.Declare(Session).Complete).IsFalse();
        var bridge = Bridge(Decline);
        await Assert.That(_refusals.Declare(Session).Complete).IsTrue();

        var result = await bridge.HandleAsync(McpTool("publish"), CancellationToken.None);

        await Assert.That(result?.Str("action")).IsEqualTo("decline");
        await Assert.That(_cards).IsEqualTo(1);
        await Assert.That(_refusals.Declare(Session).Complete).IsFalse();
    }
}
