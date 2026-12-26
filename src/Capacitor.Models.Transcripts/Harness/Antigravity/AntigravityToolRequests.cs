using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Antigravity;

/// What an Antigravity tool call asks for, from its own name and the arguments <see cref="AntigravityToolNames"/> gives
/// it. A call that translation left alone does not match the shape kcap knows, and gets no operation.
static class AntigravityToolRequests {
    /// <param name="native">The call's own arguments: the name of an MCP tool's server is not in the translated ones.</param>
    public static ToolRequest Of(string name, Struct? native, Struct? arguments) {
        var path = arguments.Str("file_path");

        return name switch {
            "run_command"  => arguments.Str("command") is { } command ? ToolRequest.Shell(command, "command", native.Str("Cwd")) : new(AcpToolKind.Execute, ToolTerms.Via.Shell),
            "read_file" or "view_file" => Native(name, path is null ? null : ToolOperations.Read(path, arguments.Num("offset"), arguments.Num("limit"))),
            "edit_file" or "replace_file_content" or "multi_replace_file_content" => Native(name, Change(ToolTerms.Change.Edit, path)),
            "write_file" or "write_to_file" => Native(name, Change(ToolTerms.Change.Write, path)) with {
                Inputs = path is not null && arguments.Str("content") is not null ? [ToolRequest.Input(ToolTerms.Input.Content, "content")] : [],
            },
            "list_dir"     => Native(name, arguments.Str("path") is { } directory ? ToolOperations.ListFiles(directory) : null),
            "grep_search"  => Native(name, arguments.Str("pattern") is { } query ? ToolOperations.SearchFiles(query, arguments.Str("path")) : null),
            "find_by_name" => Native(name, arguments.Str("pattern") is { } glob ? ToolOperations.ListFiles(arguments.Str("path"), glob) : null),
            "search_web"   => ToolRequest.Native(AcpToolKind.Search, arguments.Str("query") is { } query ? ToolOperations.SearchWeb(query) : null),
            "read_url_content" => Native(name, arguments.Str("Url") is { } url ? ToolOperations.Fetch(url) : null),
            "view_file_outline" or "view_code_item" or "codebase_search" => Native(name),
            "call_mcp_tool" => ToolRequest.McpCall(native.Str("ServerName") is { } server && native.Str("ToolName") is { } tool ? McpEndpoints.Reported(server, tool) : null),
            "read_resource" when native.Str("ServerName") is { } server && native.Str("Uri") is { } uri
                           => ToolRequest.McpCall(McpEndpoints.Resource(server, uri)) with { Kind = AcpToolKind.Read },
            "list_resources" => ToolRequest.McpCall(McpEndpoints.ResourceList(native.Str("ServerName"))),
            _              => ToolRequest.Opaque(AntigravityToolKinds.Of(name)),
        };
    }

    static ToolRequest Native(string name, params IReadOnlyList<ToolOperation?> operations) => ToolRequest.Native(AntigravityToolKinds.Of(name), operations);

    static ToolOperation? Change(string op, string? path) => path is null ? null : ToolOperations.Change(op, path);
}
