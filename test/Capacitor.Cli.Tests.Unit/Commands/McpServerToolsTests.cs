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
        ["kcap-comments"]    = McpCommentsServer.BuildToolsList(),
        ["kcap-knowledge"]   = McpKnowledgeServer.BuildToolsList(),
        ["kcap-review"]      = McpReviewServer.BuildToolsList(),
    };

    /// <summary>The telemetry catalog's tool list cannot drift from what the servers serve: a tool missing from it
    /// would only ever be reported as <c>other</c>.</summary>
    [Test]
    public async Task The_catalog_lists_exactly_the_tools_each_server_serves() {
        var served  = Served.ToDictionary(s => s.Key, s => string.Join(",", s.Value.Select(t => t.Name).Distinct().Order(StringComparer.Ordinal)));
        var catalog = McpServerTools.ByServer.ToDictionary(s => s.Key, s => string.Join(",", s.Value.Order(StringComparer.Ordinal)));

        await Assert.That(catalog).IsEquivalentTo(served);
    }
}
