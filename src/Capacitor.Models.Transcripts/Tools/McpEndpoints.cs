using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Tools;

/// Builds the endpoint of an MCP call, saying how its identity is known. A recorder never fills in the endpoint's
/// `server_key`.
public static class McpEndpoints {
    const string Separator = "__";

    public static ToolMcpEndpoint Reported(string server, string tool) => Tool(server, tool, ToolTerms.Provenance.HarnessReported);

    public static ToolMcpEndpoint Resource(string server, string uri) => new() {
        Server = server, Method = ToolTerms.McpMethod.ReadResource, ResourceUri = uri, Provenance = ToolTerms.Provenance.HarnessReported,
    };

    public static ToolMcpEndpoint ResourceList(string? server) {
        var endpoint = new ToolMcpEndpoint { Method = ToolTerms.McpMethod.ListResources, Provenance = ToolTerms.Provenance.HarnessReported };
        if (server is not null) endpoint.Server = server;
        return endpoint;
    }

    /// The server and tool in a `mcp__server__tool` name. Null when its underscores can be split in more than one way.
    public static ToolMcpEndpoint? Parse(string qualifiedName) {
        if (!IsQualified(qualifiedName)) return null;

        var name = qualifiedName["mcp__".Length..];
        var at   = name.IndexOf(Separator, StringComparison.Ordinal);
        if (at <= 0 || at + Separator.Length >= name.Length || name.LastIndexOf(Separator, StringComparison.Ordinal) != at) return null;

        return Tool(name[..at], name[(at + Separator.Length)..], ToolTerms.Provenance.NameParsed);
    }

    public static bool IsQualified(string name) => name.StartsWith("mcp__", StringComparison.Ordinal);

    static ToolMcpEndpoint Tool(string server, string tool, string provenance) =>
        new() { Server = server, Tool = tool, Method = ToolTerms.McpMethod.CallTool, Provenance = provenance };
}
