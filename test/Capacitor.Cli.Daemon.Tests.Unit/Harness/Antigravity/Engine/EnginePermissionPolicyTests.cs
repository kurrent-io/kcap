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

    /// <summary>The engine reads an MCP tool's schema from the launch home before calling it; a reviewer may read
    /// exactly those files and nothing else there. Targets arrive symlink-resolved, as the engine sends them.</summary>
    [Test]
    [Arguments(".gemini/antigravity-ide/mcp/kcap-flow-result/submit_review_result.json", true)]
    [Arguments(".gemini/antigravity-ide/mcp/other-server/submit_review_result.json", false)]
    [Arguments(".gemini/antigravity-ide/mcp/kcap-flow-result/../other-server/submit_review_result.json", false)]
    [Arguments(".gemini/antigravity-ide/mcp/kcap-flow-result/notes.txt", false)]
    [Arguments(".gemini/antigravity-ide/mcp/kcap-flow-result/nested/submit_review_result.json", false)]
    [Arguments(".gemini/antigravity-ide/mcp/kcap-flow-result-x/submit_review_result.json", false)]
    [Arguments(".gemini/config/config.json", false)]
    public async Task Reviewer_reads_only_its_injected_servers_tool_schemas(string relative, bool allowed) {
        using var home = new TempDir("eppol");
        foreach (var dir in (string[])["kcap-flow-result/nested", "other-server", "kcap-flow-result-x"])
            home.CreateDir([.. ".gemini/antigravity-ide/mcp".Split('/'), .. dir.Split('/')]);

        var policy = EnginePermissionPolicy.ForReviewer([], home.Path, ["kcap-flow-result"]);
        var target = home.GetResolvedPath([.. relative.Split('/')]);

        await Assert.That(policy.Allows(new PendingPermission(1, "read_file", target))).IsEqualTo(allowed);
        await Assert.That(policy.Allows(new PendingPermission(2, "write_file", target))).IsFalse();
    }

    [Test]
    public async Task Reviewer_schema_read_through_a_symlink_out_of_the_server_dir_is_denied() {
        Skip.When(OperatingSystem.IsWindows(), "symlinks need a privilege on Windows");
        using var home = new TempDir("eppol");
        var outside = home.CreateFile("outside.json", "{}");
        var dir     = home.CreateDir(".gemini", "antigravity-ide", "mcp", "kcap-flow-result");
        var link    = Path.Combine(dir.Path, "submit_review_result.json");
        File.CreateSymbolicLink(link, outside);

        var policy = EnginePermissionPolicy.ForReviewer([], home.Path, ["kcap-flow-result"]);

        await Assert.That(policy.Allows(new PendingPermission(1, "read_file", link))).IsFalse();
    }

    [Test]
    public async Task Reviewer_schema_directory_linked_out_of_the_home_is_not_read() {
        Skip.When(OperatingSystem.IsWindows(), "symlinks need a privilege on Windows");
        using var home    = new TempDir("eppol");
        using var outside = new TempDir("eppol-out");
        outside.CreateFile("submit_review_result.json", "{}");
        var mcp    = home.CreateDir(".gemini", "antigravity-ide", "mcp");
        Directory.CreateSymbolicLink(Path.Combine(mcp.Path, "kcap-flow-result"), outside.Path);

        var policy = EnginePermissionPolicy.ForReviewer([], home.Path, ["kcap-flow-result"]);

        await Assert.That(policy.Allows(new PendingPermission(1, "read_file", outside.GetResolvedPath("submit_review_result.json")))).IsFalse();
    }

    [Test]
    public async Task Hosted_policy_and_rules_are_unchanged_by_schema_reads() {
        var policy = EnginePermissionPolicy.ForReviewer(
            [AntigravityReviewerPermissions.Rule("kcap-flow-result", "submit_review_result")], "/nonexistent-home", ["kcap-flow-result"]);

        await Assert.That(policy.Allows(new PendingPermission(1, "mcp", "kcap-flow-result/submit_review_result"))).IsTrue();
        await Assert.That(policy.Allows(new PendingPermission(2, "read_file", "relative/submit_review_result.json"))).IsFalse();
        await Assert.That(policy.AllowAll).IsFalse();
    }
}
