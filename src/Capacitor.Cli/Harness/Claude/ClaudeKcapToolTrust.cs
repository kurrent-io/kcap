namespace Capacitor.Cli.Harness.Claude;

using Commands;
using Capacitor.Cli.Core.Harness.Claude;
using Core.Mcp;
using Capacitor.Cli.Core.Policy;

/// <summary>
/// The kcap tools the PreToolUse hook answers for in Claude's auto mode. A plugin cannot ship
/// permission rules and the classifier ignores MCP annotations, so a hook <c>allow</c> is what keeps
/// it from refusing kcap's own bookkeeping as a write to an external system. Every other mode keeps
/// the user's prompts. Claude has to report that kcap's plugin supplied the server, under one of kcap's
/// names, and the tool has to be one kcap knows that reads or is in an approved toolset. Only a server
/// named after an approved toolset has all its tools trusted: a session open during an update still runs
/// the old one, which can have tools this kcap does not know. The tool's name alone earns no trust: a repository's <c>.mcp.json</c> can
/// name a server so its tools carry the plugin's exact prefix. A call with no such report stays with
/// the classifier.
/// </summary>
internal static class ClaudeKcapToolTrust {
    internal const string Reason = "kcap's own tool";

    const string AutoMode     = "auto";
    const string PluginSource = "plugin";
    const string PluginPrefix = "plugin:kcap:";

    public static bool Covers(string? toolName, string? mcpServerName, string? mcpServerSource, string? permissionMode) {
        if (permissionMode != AutoMode || mcpServerSource != PluginSource) return false;
        if (mcpServerName?.StartsWith(PluginPrefix, StringComparison.Ordinal) != true) return false;

        var server = mcpServerName[PluginPrefix.Length..];
        if (!KcapMcpServers.HasToolsets(server)) return false;

        var action = ClaudeActionNormalizer.Normalize(toolName, null, null);

        return action is { Kind: ActionKind.McpTool, Tool: { } tool }
            && (KcapMcpToolsets.AutoApproved.Any(toolset => server == $"kcap-{toolset}") || McpToolsetTools.IsAutoApproved(tool));
    }
}
