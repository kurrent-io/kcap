using Capacitor.Cli.Commands;
using Capacitor.Telemetry.Catalog;

namespace Capacitor.Cli.Tests.Unit.Commands;

public class McpServerToolsTests {
    /// <summary>Every server that reports tool use, with the tools it can serve.</summary>
    static readonly Dictionary<string, IEnumerable<McpTool>> Served = new() {
        ["kcap-sessions"]    = McpSessionsServer.BuildToolsList(),
        ["kcap-judge"]       = [.. McpJudgeServer.ToolsFor(evidence: false), .. McpJudgeServer.ToolsFor(evidence: true)],
        ["kcap-flow-result"] = McpFlowResultServer.BuildToolsList(),
        ["kcap-pass"]        = McpPassServer.BuildToolsList(),
        ["kcap-flows"]       = McpFlowsServer.BuildToolsList(),
        ["kcap-memory"]      = McpMemoryServer.BuildToolsList(),
        ["kcap-workitems"]   = McpWorkItemsServer.BuildToolsList(),
        ["kcap-plans"]       = McpPlansServer.BuildToolsList(),
        ["kcap-handoff"]     = McpHandoffServer.BuildToolsList(),
        ["kcap-analytics"]   = McpAnalyticsServer.BuildToolsList(),
        ["kcap-pages"]       = McpArtefactsServer.BuildToolsList(),
        ["kcap-sharing"]     = McpSharingServer.BuildToolsList(),
        ["kcap-knowledge"]   = McpKnowledgeServer.BuildToolsList(),
        ["kcap-review"]      = McpReviewServer.BuildToolsList(),
    };

    /// <summary>Names an older kcap still reports its calls under.</summary>
    static readonly Dictionary<string, string[]> Retired = new() {
        ["kcap-pass"]   = ["message", "pass", "what_else"],
        ["kcap-review"] = ["get_file_context", "get_transcript", "list_sessions", "search_context"],
    };

    /// <summary>The telemetry catalog's tool list cannot drift from what the servers serve: a tool missing from it
    /// would only ever be reported as <c>other</c>.</summary>
    [Test]
    public async Task The_catalog_lists_exactly_the_tools_each_server_serves_or_served() {
        var served  = Served.ToDictionary(s => s.Key, s => string.Join(",",
            s.Value.Select(t => t.Name).Concat(Retired.GetValueOrDefault(s.Key) ?? []).Distinct().Order(StringComparer.Ordinal)));
        var catalog = McpServerTools.ByServer.ToDictionary(s => s.Key, s => string.Join(",", s.Value.Order(StringComparer.Ordinal)));

        await Assert.That(catalog).IsEquivalentTo(served);
    }

    [Test]
    public async Task No_toolset_answers_to_a_retired_name() {
        foreach (var name in Retired.Values.SelectMany(n => n))
            await Assert.That(McpToolsetTools.Has(name)).IsFalse().Because(name);
    }
}
