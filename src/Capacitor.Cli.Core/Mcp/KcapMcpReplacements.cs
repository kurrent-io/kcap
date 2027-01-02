using System.Collections.Frozen;
using Capacitor.Telemetry.Catalog;

namespace Capacitor.Cli.Core.Mcp;

/// <summary>The server names kcap registered while each toolset had a server of its own. Agent configs, stored flow
/// definitions and flow requests can still hold them.</summary>
public static class KcapMcpReplacements {
    /// <summary>Each name that is gone, and the server its tools are on. Three of the old names are also names of today's
    /// servers, so they are not here.</summary>
    public static readonly FrozenDictionary<string, string> ByOldName = new Dictionary<string, string> {
        ["kcap-workitems"] = "kcap-work",
        ["kcap-plans"]     = "kcap-work",
        ["kcap-sessions"]  = "kcap-work",
        ["kcap-review"]    = "kcap-work",
        ["kcap-handoff"]   = "kcap-work",
        ["kcap-analytics"] = "kcap-work",
        ["kcap-memory"]    = "kcap-knowledge",
        ["kcap-pages"]     = "kcap-sharing",
        ["kcap-artefacts"] = "kcap-sharing",
        ["kcap-pass"]      = "kcap-sharing",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>Each tool name that is gone, and the one the tool has now.</summary>
    public static readonly FrozenDictionary<string, string> RenamedTools = new Dictionary<string, string> {
        ["get_transcript"]   = "get_pr_transcript",
        ["list_sessions"]    = "list_pr_sessions",
        ["search_context"]   = "search_pr_context",
        ["get_file_context"] = "get_pr_file_context",
        ["pass"]             = "pass_to_colleague",
        ["message"]          = "message_colleague",
        ["what_else"]        = "get_pass_details",
    }.ToFrozenDictionary();

    /// <summary>The names a call's server and tool go by: the ones it came with, and for a kcap tool the ones they had while
    /// its toolset was a server of its own. A server keeps the plugin's prefix where it has one.</summary>
    public static (IReadOnlyList<string> Servers, IReadOnlyList<string> Tools) NamesOf(string server, string tool) {
        const string plugin = "plugin_kcap_";

        var prefix = server.StartsWith(plugin, StringComparison.Ordinal) ? plugin : "";
        if (!KcapMcpServers.HasToolsets(server[prefix.Length..])) return ([server], [tool]);

        return ([server, .. KcapMcpToolsets.Names.Select(t => $"kcap-{t}").Where(s => McpServerTools.ByServer[s].Contains(tool)).Select(s => prefix + s)],
                [tool, .. RenamedTools.Where(r => r.Value == tool).Select(r => r.Key)]);
    }

    /// <summary>What kcap registered under <paramref name="name"/> then, null for a name it did not use.</summary>
    /// <param name="driver">The harness it was registered with, where that is stamped (see <see cref="KcapMcpServers.ForHarness"/>).</param>
    public static KcapMcpServer? OldRegistration(string name, string? driver = null) {
        if (!ByOldName.ContainsKey(name) && name is not ("kcap-knowledge" or "kcap-sharing" or KcapMcpServers.FlowsServerName)) return null;

        name = name.ToLowerInvariant();
        string[] args = ["mcp", name["kcap-".Length..]];
        if (name == KcapMcpServers.FlowsServerName && driver is not null) args = [.. args, KcapMcpServers.DriverArg, driver];

        return new(name, args,
            NeedsProjectCwd: name is not ("kcap-review" or "kcap-handoff" or "kcap-sharing" or "kcap-pass"),
            Description: null,
            ToolTimeout: name is KcapMcpServers.FlowsServerName or "kcap-pass" ? TimeSpan.FromMinutes(10) : null);
    }

    /// <summary>The toolset an entry of an agent's config has by one of the commands that serve a single one, whatever
    /// options follow it. Null for an entry that starts anything else, and for one under a name kcap did not use.</summary>
    public static string? OldToolset(string name, IReadOnlyList<string> args) =>
        OldRegistration(name) is not null && args is ["mcp", not ['-', ..], ..] && KcapMcpServers.ToolsetsIn(args) is [var toolset]
     && KcapMcpToolsets.Names.Contains(toolset) ? toolset : null;
}
