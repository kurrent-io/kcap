using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Core.Tests.Unit.Mcp;

public class KcapMcpServersTests {
    [Test]
    public async Task All_contains_the_thirteen_canonical_servers() {
        var names = KcapMcpServers.All.Select(s => s.Name).ToArray();
        await Assert.That(names).IsEquivalentTo(new[] { "kcap-review", "kcap-sessions", "kcap-flows", "kcap-memory", "kcap-workitems", "kcap-plans", "kcap-handoff", "kcap-pages", "kcap-sharing", "kcap-comments", "kcap-analytics", "kcap-knowledge", "kcap-pass" });
    }

    [Test]
    public async Task ForCodex_is_the_full_set_including_workitems() {
        var names = KcapMcpServers.ForCodex.Select(s => s.Name).ToArray();
        await Assert.That(names).IsEquivalentTo(new[] { "kcap-review", "kcap-sessions", "kcap-flows", "kcap-memory", "kcap-workitems", "kcap-plans", "kcap-handoff", "kcap-pages", "kcap-sharing", "kcap-comments", "kcap-analytics", "kcap-knowledge", "kcap-pass" });
    }

    [Test]
    public async Task ForCursor_is_the_full_set_including_workitems() {
        var names = KcapMcpServers.ForCursor.Select(s => s.Name).ToArray();
        await Assert.That(names).IsEquivalentTo(new[] { "kcap-review", "kcap-sessions", "kcap-flows", "kcap-memory", "kcap-workitems", "kcap-plans", "kcap-handoff", "kcap-pages", "kcap-sharing", "kcap-comments", "kcap-analytics", "kcap-knowledge", "kcap-pass" });
    }

    [Test]
    public async Task ForHarness_stamps_only_the_flows_and_comments_entries_with_the_driver_vendor() {
        var servers = KcapMcpServers.ForHarness("cursor");

        // Same servers, same order as the bare set — only the stamped entries' args change.
        await Assert.That(servers.Select(s => s.Name).ToArray())
            .IsEquivalentTo(KcapMcpServers.ForCursor.Select(s => s.Name).ToArray());

        await Assert.That(servers.Single(s => s.Name == "kcap-flows").Args).IsEquivalentTo(new[] { "mcp", "flows", "--driver", "cursor" });
        await Assert.That(servers.Single(s => s.Name == "kcap-comments").Args).IsEquivalentTo(new[] { "mcp", "comments", "--driver", "cursor" });

        // Every other server is byte-identical to the bare set (no accidental stamp elsewhere).
        foreach (var s in servers.Where(s => s.Name is not ("kcap-flows" or "kcap-comments"))) {
            var bare = KcapMcpServers.ForCursor.Single(b => b.Name == s.Name);
            await Assert.That(s.Args).IsEquivalentTo(bare.Args);
        }
    }

    [Test]
    public async Task ForHarness_leaves_the_bare_All_list_unstamped() {
        // ForHarness must not mutate the shared descriptors — the audit/registry read All as the
        // canonical prefix, so a leaked stamp there would misclassify every unstamped entry.
        _ = KcapMcpServers.ForHarness("kiro");
        var flows = KcapMcpServers.All.Single(s => s.Name == "kcap-flows");
        await Assert.That(flows.Args).IsEquivalentTo(new[] { "mcp", "flows" });
    }

    [Test]
    public async Task Review_is_the_only_non_repo_scoped_server() {
        var repoScoped = KcapMcpServers.All.Where(s => s.NeedsProjectCwd).Select(s => s.Name).ToArray();
        await Assert.That(repoScoped).IsEquivalentTo(new[] { "kcap-sessions", "kcap-flows", "kcap-memory", "kcap-workitems", "kcap-plans", "kcap-pages", "kcap-analytics", "kcap-knowledge" });
    }

    [Test]
    public async Task Knowledge_keeps_per_call_approval() {
        var knowledge = KcapMcpServers.All.Single(s => s.Name == "kcap-knowledge");
        await Assert.That(knowledge.AutoApprove).IsFalse();
        await Assert.That(knowledge.Args).IsEquivalentTo(new[] { "mcp", "knowledge" });
    }

    [Test]
    public async Task Auto_approve_covers_reads_and_own_record_writers_only() {
        var approved = KcapMcpServers.All.Where(s => s.AutoApprove).Select(s => s.Name).ToArray();
        await Assert.That(approved).IsEquivalentTo(new[] {
            "kcap-review", "kcap-sessions", "kcap-analytics", "kcap-workitems", "kcap-plans", "kcap-handoff"
        });
    }

    /// <summary>Flows waits on a reviewer, and a pass on a send and its follow-up, each with a 100-second budget.</summary>
    [Test]
    public async Task Flows_and_pass_are_the_servers_whose_tool_calls_outlast_a_default_timeout() {
        var timed = KcapMcpServers.All.Where(s => s.ToolTimeout is not null).ToArray();
        await Assert.That(timed.Select(s => s.Name).ToArray()).IsEquivalentTo(new[] { "kcap-flows", "kcap-pass" });
        foreach (var server in timed) await Assert.That(server.ToolTimeout).IsEqualTo(TimeSpan.FromMinutes(10));
    }
}
