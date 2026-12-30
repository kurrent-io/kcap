using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Replay;

/// The MCP endpoint of a call, as known when it was requested or else when it finished. <paramref name="Disputed"/> is the
/// one the result named when that is another endpoint: both stay visible, and the calls cannot be grouped under either.
public sealed record ToolEndpoint(ToolMcpEndpoint Endpoint, ToolMcpEndpoint? Disputed = null) {
    /// Groups the endpoint's calls across installations. A spelling alone never can.
    public string? GroupKey => Disputed is null && Endpoint.HasServerKey ? Endpoint.ServerKey : null;

    internal static ToolEndpoint? Of(ToolCallInfo? call, ToolMcpEndpoint? reported) {
        var requested = call?.Invocation?.Mcp;
        if (requested is null) return reported is null || call is not null && !Names(call.ToolName, reported) ? null : new(reported);
        if (reported is null || Same(requested, reported)) return new(requested);

        return new(requested, reported);
    }

    static bool Same(ToolMcpEndpoint requested, ToolMcpEndpoint reported) =>
        IsSpelled(requested.Server, reported.Server) && IsSpelled(requested.Tool, reported.Tool)
     && (!requested.HasMethod || !reported.HasMethod || requested.Method == reported.Method)
     && requested.ResourceUri == reported.ResourceUri && requested.PromptName == reported.PromptName;

    /// A bridge registers a tool under a name made from its endpoint. Only a name the endpoint reproduces is that.
    static bool Names(string toolName, ToolMcpEndpoint endpoint) =>
        IsSpelled(toolName, $"{endpoint.Server}_{endpoint.Tool}") || IsSpelled(toolName, $"mcp__{endpoint.Server}__{endpoint.Tool}");

    /// A harness replaces what its own tool names cannot hold, so either side may be the sanitised one.
    static bool IsSpelled(string a, string b) =>
        a.Length == b.Length && a.Zip(b).All(p => p.First == p.Second || !char.IsAsciiLetterOrDigit(p.First) && !char.IsAsciiLetterOrDigit(p.Second));
}
