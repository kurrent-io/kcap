using Capacitor.Cli.Commands;
using Capacitor.Cli.Harness.Claude;

namespace Capacitor.Cli.Tests.Unit.Harness.Claude;

public class ClaudeKcapToolTrustTests {
    /// <summary>Spelled out here, so that changing what kcap approves takes a change to this list too.</summary>
    static readonly string[] ApprovedWhole = ["workitems", "plans", "sessions", "review", "handoff", "analytics"];

    static bool Trusted(string server, string tool) => ClaudeKcapToolTrust.Covers($"mcp__plugin_kcap_{server}__{tool}", $"plugin:kcap:{server}", "plugin", "auto");

    /// <summary>Here the server's name must neither win nor lose a tool its trust: one called <c>kcap-work</c> can hold any toolset.</summary>
    [Test]
    [Arguments(null)]
    [Arguments("kcap")]
    [Arguments("kcap-work")]
    [Arguments("kcap_work")]
    [Arguments("kcap-knowledge")]
    [Arguments("kcap-sharing")]
    [Arguments("kcap-flows")]
    public async Task Each_tool_is_trusted_as_its_toolset_is_whatever_server_has_it(string? server) {
        var tools = McpToolsetTools.ByToolset.SelectMany(s => s.Value, (s, tool) => (Toolset: s.Key, Tool: tool)).ToList();
        await Assert.That(tools.Count).IsEqualTo(99);

        foreach (var (toolset, tool) in tools)
            await Assert.That(Trusted(server ?? $"kcap-{toolset}", tool.Name))
                .IsEqualTo(ApprovedWhole.Contains(toolset) || tool.Annotations.ReadOnlyHint is true).Because($"{tool.Name} of {toolset}");
    }

    /// <summary>A session that was open during an update still runs the old kcap's server, and 1.4.4 had these tools.</summary>
    [Test]
    [Arguments("declare_work_item")]
    [Arguments("get_session_work_items")]
    [Arguments("declare_work_breakdown")]
    [Arguments("retract_work_breakdown")]
    [Arguments("declare_work_relation")]
    [Arguments("retract_work_relation")]
    [Arguments("get_work_item_topology")]
    [Arguments("merge_work_item")]
    [Arguments("detach_work_item")]
    [Arguments("declare_work_incomplete")]
    public async Task A_tool_this_kcap_does_not_know_is_trusted_on_the_server_it_had(string tool) =>
        await Assert.That(Trusted("kcap-workitems", tool)).IsTrue();

    [Test]
    public async Task Every_tool_is_trusted_on_the_server_of_an_approved_toolset() {
        string[] tools = [.. McpToolsetTools.ByToolset.Values.SelectMany(t => t).Select(t => t.Name), "no_such_tool"];

        foreach (var toolset in ApprovedWhole)
        foreach (var tool in tools)
            await Assert.That(Trusted($"kcap-{toolset}", tool)).IsTrue().Because($"{tool} on {toolset}");
    }

    [Test]
    [Arguments("kcap", "no_such_tool")]
    [Arguments("kcap-work", "merge_work_item")]
    [Arguments("kcap", "merge_work_item")]
    [Arguments("kcap-flows", "merge_work_item")]
    [Arguments("kcap-pages", "merge_work_item")]
    [Arguments("kcap-workitems2", "merge_work_item")]
    [Arguments("kcap-Workitems", "no_such_tool")]
    [Arguments("linear", "get_plan")]
    [Arguments("my-kcap", "get_plan")]
    [Arguments("kcapfoo", "get_plan")]
    [Arguments("kcap-judge", "get_transcript")]
    [Arguments("kcap-judge", "list_turns")]
    [Arguments("kcap-flow-result", "get_plan")]
    public async Task Anything_else_is_not_trusted(string server, string tool) => await Assert.That(Trusted(server, tool)).IsFalse();

    [Test]
    public async Task No_two_toolsets_share_a_tool_name() {
        var names = McpToolsetTools.ByToolset.Values.SelectMany(t => t).Select(t => t.Name).ToList();

        await Assert.That(names.Distinct().Count()).IsEqualTo(names.Count);
    }
}
