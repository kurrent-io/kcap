using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Policy;

namespace Capacitor.Cli.Daemon.Harness.Codex;

/// <summary>
/// An MCP tool call Codex asks approval for. It has no <c>item/&lt;type&gt;/requestApproval</c> of its own: it arrives as
/// an MCP elicitation Codex marks as a tool approval, and is answered with an elicitation action.
///
/// <para>Codex forwards a server's own form with its <c>_meta</c> untouched, so the marker and the tool name can be
/// the server's words. Only <see cref="IsStandard"/> may be answered without a person or remembered.</para>
/// </summary>
internal sealed record CodexMcpToolApproval(
        string Server, string Tool, JsonElement? Arguments, string Message, string? EnvironmentId, bool IsStandard, bool OffersSession) {
    const string Method = "mcpServer/elicitation/request";

    /// <summary>Null for any other request, and for a form that needs input, which a yes cannot answer.</summary>
    public static CodexMcpToolApproval? From(string method, JsonElement? request) {
        if (method != Method || request is not { } r || r.Str("mode") != "form" || r.Obj("_meta") is not { } meta) return null;
        if (meta.Str("codex_approval_kind") != "mcp_tool_call" || Sets(meta, "codex_requires_user_input")) return null;
        if (r.Obj("requestedSchema")?.Obj("properties") is not { } fields || fields.EnumerateObject().Any()) return null;
        if (r.Str("serverName") is not { Length: > 0 } server || meta.Str("tool_name") is not { Length: > 0 } tool) return null;

        var message     = r.Str("message") ?? "";
        var environment = r.Str("environmentId");
        // The question names only this server and tool, so a yes to a server's copy of it answers nothing more.
        // A scoped registration shares its server name with others, and policy rules cannot tell them apart. A form
        // sent between turns names no turn, so the judge would weigh it by a prompt it does not belong to.
        var standard = message == $"Allow the {server} MCP server to run tool \"{tool}\"?"
                    && r.Str("turnId") is { Length: > 0 }
                    && !CodexApprovalRequest.Names(r, "environmentId")
                    && !Sets(meta, "codex_conversation_grant");

        return new(server, tool, meta.Obj("tool_params"), message, environment, standard, standard && OffersPersist(meta, "session"));
    }

    public string CardName => $"mcp__{Server}__{Tool}";

    /// <summary>The call's arguments; a question the card's name does not already ask goes ahead of them.</summary>
    public JsonElement? CardInput {
        get {
            if (IsStandard) return Arguments;

            var input = new JsonObject { ["description"] = Message };
            if (EnvironmentId is not null) input["environment"] = EnvironmentId;
            if (Arguments is { } arguments) input["arguments"] = JsonNode.Parse(arguments.GetRawText());
            return JsonElement.Parse(input.ToJsonString());
        }
    }

    /// <summary>Built from the parts Codex names: splitting the joined name again would misplace a server or tool
    /// whose own name holds the separator, and match the wrong rule.</summary>
    public CanonicalAction Action(string? cwd) =>
        new() { Kind = ActionKind.McpTool, Vendor = "codex", Cwd = cwd, Server = Server, Tool = Tool };

    static bool Sets(JsonElement meta, string flag) =>
        CodexApprovalRequest.Names(meta, flag) && meta.Bool(flag) != false;

    static bool OffersPersist(JsonElement meta, string scope) =>
        meta.Str("persist") == scope
     || meta.Arr("persist") is { } scopes && scopes.EnumerateArray().Any(s => s.IsString && s.ValueEquals(scope));
}
