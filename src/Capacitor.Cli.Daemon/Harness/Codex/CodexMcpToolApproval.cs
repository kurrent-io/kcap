using System.Text.Json;
using Capacitor.Cli.Core.Policy;

namespace Capacitor.Cli.Daemon.Harness.Codex;

/// <summary>
/// An MCP tool call Codex asks approval for. It has no <c>item/&lt;type&gt;/requestApproval</c> of its own: it arrives as
/// an MCP elicitation Codex marks as a tool approval, and is answered with an elicitation action.
/// </summary>
internal sealed record CodexMcpToolApproval(string Server, string Tool, JsonElement? Arguments, bool OffersSession) {
    const string Method = "mcpServer/elicitation/request";

    /// <summary>Null for any other request, and for a form with fields to fill in, which a yes cannot answer.</summary>
    public static CodexMcpToolApproval? From(string method, JsonElement? request) =>
        method == Method
     && request is { } r
     && r.Obj("_meta") is { } meta
     && meta.Str("codex_approval_kind") == "mcp_tool_call"
     && r.Str("serverName") is { Length: > 0 } server
     && meta.Str("tool_name") is { Length: > 0 } tool
     && r.Obj("requestedSchema")?.Obj("properties") is { } fields && !fields.EnumerateObject().Any()
            ? new(server, tool, meta.Obj("tool_params"), OffersPersist(meta, "session"))
            : null;

    /// <summary>The name permission cards read an MCP call by.</summary>
    public string CardName => $"mcp__{Server}__{Tool}";

    /// <summary>Built from the parts Codex names: splitting the joined name again would misplace a server or tool
    /// whose own name holds the separator, and match the wrong rule.</summary>
    public CanonicalAction Action(string? cwd) =>
        new() { Kind = ActionKind.McpTool, Vendor = "codex", Cwd = cwd, Server = Server, Tool = Tool };

    static bool OffersPersist(JsonElement meta, string scope) =>
        meta.Str("persist") == scope
     || meta.Prop("persist") is { IsArray: true } scopes
     && scopes.EnumerateArray().Any(s => s.ValueKind == JsonValueKind.String && s.ValueEquals(scope));
}
