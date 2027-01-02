using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Core.Tests.Unit.Mcp;

public class KcapMcpServersTests {
    static readonly string[] Names = ["kcap-work", "kcap-knowledge", "kcap-sharing", "kcap-flows"];

    static KcapMcpServer Server(string name) => KcapMcpServers.All.Single(s => s.Name == name);

    [Test]
    public async Task All_contains_the_four_servers_and_every_harness_gets_them() {
        await Assert.That(KcapMcpServers.All.Select(s => s.Name)).IsEquivalentTo(Names);
        await Assert.That(KcapMcpServers.ForCodex.Select(s => s.Name)).IsEquivalentTo(Names);
        await Assert.That(KcapMcpServers.ForCursor.Select(s => s.Name)).IsEquivalentTo(Names);
    }

    [Test]
    [Arguments("kcap-work", "workitems,plans,sessions,review,handoff,analytics")]
    [Arguments("kcap-knowledge", "memory,knowledge")]
    [Arguments("kcap-sharing", "pages,sharing,pass")]
    [Arguments("kcap-flows", "flows")]
    public async Task Each_server_starts_the_one_command_with_its_toolsets(string name, string toolsets) =>
        await Assert.That(string.Join(' ', Server(name).Args)).IsEqualTo($"mcp --toolsets {toolsets}");

    [Test]
    public async Task ForHarness_stamps_only_the_flows_entry_with_the_driver_vendor() {
        foreach (var s in KcapMcpServers.ForHarness("cursor")) {
            string[] stamp = s.Name == "kcap-flows" ? ["--driver", "cursor"] : [];

            await Assert.That(s.Args.SequenceEqual([.. Server(s.Name).Args, .. stamp])).IsTrue().Because(s.Name);
        }
    }

    [Test]
    public async Task ForHarness_leaves_the_bare_All_list_unstamped() {
        // ForHarness must not mutate the shared descriptors — the audit/registry read All as the
        // canonical prefix, so a leaked stamp there would misclassify every unstamped entry.
        _ = KcapMcpServers.ForHarness("kiro");

        await Assert.That(Server("kcap-flows").Args).DoesNotContain("--driver");
    }

    [Test]
    public async Task Every_server_runs_in_the_project_directory() =>
        await Assert.That(KcapMcpServers.All.All(s => s.NeedsProjectCwd)).IsTrue();

    /// <summary>The trust a harness gives a whole server covers every tool on it, so a server has to be approved exactly
    /// when each toolset on it would be by itself.</summary>
    [Test]
    public async Task Only_work_is_auto_approved_and_every_toolset_keeps_the_approval_it_has_alone() {
        string[] approved = ["workitems", "plans", "sessions", "review", "handoff", "analytics"];

        await Assert.That(KcapMcpServers.All.Where(s => s.AutoApprove).Select(s => s.Name)).IsEquivalentTo(["kcap-work"]);

        foreach (var server in KcapMcpServers.All)
        foreach (var toolset in server.Toolsets)
            await Assert.That(server.AutoApprove).IsEqualTo(approved.Contains(toolset)).Because($"{toolset} on {server.Name}");
    }

    /// <summary>Flows waits on a reviewer, and a pass on a send and its follow-up, each with a 100-second budget.</summary>
    [Test]
    public async Task Flows_and_sharing_are_the_servers_whose_tool_calls_outlast_a_default_timeout() {
        var timed = KcapMcpServers.All.Where(s => s.ToolTimeout is not null).ToArray();
        await Assert.That(timed.Select(s => s.Name)).IsEquivalentTo(["kcap-flows", "kcap-sharing"]);
        foreach (var server in timed) await Assert.That(server.ToolTimeout).IsEqualTo(TimeSpan.FromMinutes(10));
    }

    [Test]
    public async Task Every_replaced_name_is_retired() =>
        await Assert.That(KcapMcpServers.Retired).IsEquivalentTo(KcapMcpReplacements.ByOldName.Keys);
}
