using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Commands;

/// <summary><c>kcap mcp --toolsets</c>: one process for any toolsets of <see cref="KcapMcpToolsets"/>.</summary>
/// <param name="isOutOfScope">See <see cref="McpCaptureScope"/>.</param>
sealed class McpToolsetServer(
        McpWorkItemsServer workItems, McpPlansServer plans, McpSessionsServer sessions, McpReviewServer review, McpHandoffServer handoff,
        McpAnalyticsServer analytics, McpMemoryServer memory, McpKnowledgeServer knowledge, McpArtefactsServer pages, McpSharingServer sharing,
        McpPassServer pass, McpFlowsServer flows, McpHostServices services, Func<Task<bool>> isOutOfScope) {
    /// <summary>How long the server waits for the capture scope before it answers <c>initialize</c>, whose text depends on it:
    /// longer than the 5 seconds each git command in that check is allowed, and short of the 10 Pi gives a server to start
    /// and list its tools.</summary>
    static readonly TimeSpan ScopeBudget = TimeSpan.FromSeconds(6);

    public async Task<int> RunAsync(McpToolsetOptions options) =>
        await McpServerHost.RunAsync("kcap", "--toolsets", await ToolsetsAsync(options), services, options.ReadOnly);

    /// <summary>Creates only what is served: a toolset may read the disk or run git for its settings.</summary>
    internal async Task<IReadOnlyList<McpToolset>> ToolsetsAsync(McpToolsetOptions options) {
        var outOfScope = new Lazy<Task<bool>>(IsOutOfScopeAsync);
        var created    = new List<McpToolset>();
        foreach (var name in KcapMcpToolsets.Names.Where(options.Toolsets.Contains))
            created.Add(await CreateAsync(name));

        return created;

        async Task<McpToolset> CreateAsync(string name) => name switch {
            "workitems" => workItems.Toolset(await outOfScope.Value),
            "plans"     => plans.Toolset(await outOfScope.Value),
            "sessions"  => sessions.Toolset(),
            "review"    => review.Toolset(options.Pr),
            "handoff"   => handoff.Toolset(),
            "analytics" => analytics.Toolset(),
            "memory"    => await memory.ToolsetAsync(),
            "knowledge" => knowledge.Toolset(),
            "pages"     => pages.Toolset(await outOfScope.Value),
            "sharing"   => sharing.Toolset(),
            "pass"      => options.Toolsets.Count == 1 ? pass.Toolset() : pass.SharedToolset(),
            "flows"     => flows.Toolset(options.Driver),
            _           => throw new ArgumentOutOfRangeException(nameof(options), name, null),
        };
    }

    /// <summary>No answer counts as out of scope: the session may be one the user keeps out of kcap, and in-scope
    /// instructions would have its agent send plans and work items.</summary>
    async Task<bool> IsOutOfScopeAsync() {
        try {
            // On its own thread, because the check reads files and the process list before it first yields.
            return await Task.Run(isOutOfScope).WaitAsync(ScopeBudget, services.Time);
        } catch (Exception ex) {
            await McpStdioLoop.LogAsync($"kcap mcp: could not tell whether this session is in kcap's capture scope, so it is taken to be outside: {ex.Message}");
            return true;
        }
    }
}
