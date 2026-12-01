using Capacitor.Cli.Daemon.Harness.Antigravity;
using Capacitor.Cli.Daemon.Harness.Antigravity.Engine;

namespace Capacitor.Cli.Daemon.Tests.Unit.Harness.Antigravity.Engine;

public class EnginePermissionPolicyTests {
    [Test]
    public async Task Policy_allow_all_allows_commands() {
        var policy = new EnginePermissionPolicy(true, new HashSet<string>());

        await Assert.That(policy.Allows(new PendingPermission(1, "command", "rm -rf build"))).IsTrue();
    }

    /// <summary>The rule is written by the reviewer allow-list builder, so a match proves the two agree on its syntax.</summary>
    [Test]
    public async Task Policy_rules_allow_listed_mcp_and_deny_command() {
        var policy = new EnginePermissionPolicy(
            false,
            new HashSet<string>(StringComparer.Ordinal) { AntigravityReviewerPermissions.Rule("kcap-flow-result", "submit_review_result") });

        await Assert.That(policy.Allows(new PendingPermission(1, "mcp", "kcap-flow-result/submit_review_result"))).IsTrue();
        await Assert.That(policy.Allows(new PendingPermission(2, "mcp", "kcap-flow-result/other_tool"))).IsFalse();
        await Assert.That(policy.Allows(new PendingPermission(3, "command", "kcap-flow-result/submit_review_result"))).IsFalse();
    }
}
