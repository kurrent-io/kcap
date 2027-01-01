using System.Collections.Frozen;
using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Commands;

/// <summary>The tools of each toolset. A tool's name is enough to tell its toolset, whatever server it was called on.</summary>
static class McpToolsetTools {
    public static readonly FrozenDictionary<string, McpTool[]> ByToolset = new Dictionary<string, McpTool[]> {
        ["workitems"] = McpWorkItemsServer.BuildToolsList(),
        ["plans"]     = McpPlansServer.BuildToolsList(),
        ["sessions"]  = McpSessionsServer.BuildToolsList(),
        ["review"]    = McpReviewServer.BuildToolsList(),
        ["handoff"]   = McpHandoffServer.BuildToolsList(),
        ["analytics"] = McpAnalyticsServer.BuildToolsList(),
        ["memory"]    = McpMemoryServer.BuildToolsList(),
        ["knowledge"] = McpKnowledgeServer.BuildToolsList(),
        ["pages"]     = McpArtefactsServer.BuildToolsList(),
        ["sharing"]   = McpSharingServer.BuildToolsList(),
        ["pass"]      = McpPassServer.BuildToolsList(),
        ["flows"]     = McpFlowsServer.BuildToolsList(),
    }.ToFrozenDictionary();

    static readonly FrozenDictionary<string, (string Toolset, McpTool Tool)> ByName = ByToolset
        .SelectMany(s => s.Value, (s, tool) => (Toolset: s.Key, Tool: tool)).ToFrozenDictionary(t => t.Tool.Name);

    public static bool Has(string tool) => ByName.ContainsKey(tool);

    /// <summary>Whether kcap lets a call through without asking. False for a tool no toolset has.</summary>
    public static bool IsAutoApproved(string tool) =>
        ByName.TryGetValue(tool, out var known) && (KcapMcpToolsets.AutoApproved.Contains(known.Toolset) || known.Tool.Annotations.ReadOnlyHint is true);
}
