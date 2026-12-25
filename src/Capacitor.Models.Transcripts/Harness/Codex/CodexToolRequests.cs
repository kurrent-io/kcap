using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.WellKnownTypes;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// What a Codex tool call asks for, from the argument names Codex's own tools take.
static class CodexToolRequests {
    /// The namespace Codex puts its agent tools in; another one may reuse their names.
    const string AgentNamespace = "collaboration";

    /// <param name="ns">The call's `namespace`, which Codex writes apart from its name.</param>
    public static ToolRequest Of(string name, string? ns, Struct? arguments) {
        if (ns is { Length: > 0 }) {
            if (McpEndpoints.IsQualified(ns)) return ToolRequest.McpCall(McpEndpoints.Parse(ns.EndsWith("__", StringComparison.Ordinal) ? ns + name : $"{ns}__{name}"));
            if (ns != AgentNamespace) return ToolRequest.Opaque(CodexToolKinds.Of(ns + name, null));
        }

        return name switch {
            "apply_patch"                          => ToolRequest.Patch(arguments.Str("input") ?? arguments.Str("patch"), arguments.Str("input") is null ? "patch" : "input"),
            "exec_command"                         => Command(arguments, "cmd", arguments.Str("workdir"), arguments.Str("shell")),
            "shell" or "shell_command" or "local_shell" or "container.exec" => Command(arguments, "command", arguments.Str("workdir")),
            "write_stdin"                          => new(AcpToolKind.Execute, ToolTerms.Via.Shell),
            "exec" when arguments.Str("input") is not null => ToolRequest.Code("javascript", "input"),
            "exec"                                 => ToolRequest.Native(AcpToolKind.Execute),
            "web_search"                           => WebSearch(arguments, null),
            "tool_search"                          => ToolRequest.Native(AcpToolKind.Search, arguments.Str("query") is { } query ? ToolOperations.SearchTools(query) : null),
            "view_image"                           => ToolRequest.Native(AcpToolKind.Read, arguments.Str("path") is { } path ? ToolOperations.ViewMedia(path) : null),
            "update_plan"                          => ToolRequest.Native(AcpToolKind.Other, ToolOperations.Plan(ToolTerms.Plan.Replace)),
            "request_user_input" or "request_user_input_async" => ToolRequest.Native(AcpToolKind.Other, ToolOperations.AskUser(arguments.Arr("questions")?.Count ?? 0)),
            "read_mcp_resource" when arguments.Str("server") is { } server && arguments.Str("uri") is { } uri
                                                   => ToolRequest.McpCall(McpEndpoints.Resource(server, uri)) with { Kind = AcpToolKind.Read },
            "list_mcp_resources"                   => ToolRequest.McpCall(McpEndpoints.ResourceList(arguments.Str("server"))),
            // Code mode waits for a script with the name the agent tools wait for an agent with.
            "wait" when arguments.Value("cell_id") is not null => ToolRequest.Native(AcpToolKind.Other),
            "spawn_agent" or "send_input" or "send_message" or "followup_task" or "wait" or "wait_agent" or "resume_agent" or "close_agent" or "list_agents"
                                                   => Agent(name, AgentIds(arguments)),
            _                                      => ToolRequest.Opaque(CodexToolKinds.Of(name, null)),
        };
    }

    public static ToolRequest Command(Struct? arguments, string key, string? workingDirectory, string? shell = null) {
        // Codex runs its commands in PowerShell on Windows, and does not say so in the call.
        var isPosix = workingDirectory is not [_, ':', ..] && shell?.Contains("pwsh", StringComparison.OrdinalIgnoreCase) != true
                   && shell?.Contains("powershell", StringComparison.OrdinalIgnoreCase) != true && shell?.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase) != true;

        return arguments.Str(key) is { } script ? isPosix ? ToolRequest.Shell(script, key, workingDirectory) : ToolRequest.UnreadShell(key, workingDirectory)
             : arguments.Strings(key) is { Count: > 0 } argv ? isPosix ? ToolRequest.Shell(argv, key, workingDirectory) : ToolRequest.UnreadShell(key, workingDirectory)
             : new(AcpToolKind.Execute, ToolTerms.Via.Shell);
    }

    /// One web tool covers three actions. A page already open is named by a reference instead of its address.
    public static ToolRequest WebSearch(Struct? action, string? query) {
        switch (action.Str("type")) {
            case "open_page" or "openPage":
                return ToolRequest.Native(AcpToolKind.Fetch, action.Str("url") is { } url ? ToolOperations.Fetch(url) : null);
            case "find_in_page" or "findInPage":
                return ToolRequest.Native(AcpToolKind.Search);
            case "search" or null:
                var queries = action.Strings("queries") is { Count: > 0 } several ? several : (action.Str("query") ?? query) is { } one ? [one] : [];
                return ToolRequest.Native(AcpToolKind.Search, [.. queries.Where(q => q.Length > 0).Select(ToolOperations.SearchWeb)]);
            default:
                return ToolRequest.Native(AcpToolKind.Other);
        }
    }

    public static ToolRequest Agent(string tool, IEnumerable<string> agentIds) => ToolRequest.Native(AcpToolKind.Other, tool switch {
        // The agent a spawn starts is part of its answer.
        "spawn_agent" or "spawnAgent"                              => ToolOperations.Agent(ToolTerms.AgentAction.Spawn),
        "send_input" or "send_message" or "followup_task" or "sendInput" => ToolOperations.Agent(ToolTerms.AgentAction.Message, agentIds),
        "wait" or "wait_agent"                                     => ToolOperations.Agent(ToolTerms.AgentAction.Wait, agentIds),
        "resume_agent" or "resumeAgent"                            => ToolOperations.Agent(ToolTerms.AgentAction.Resume, agentIds),
        "close_agent" or "closeAgent"                              => ToolOperations.Agent(ToolTerms.AgentAction.Close, agentIds),
        "list_agents"                                              => ToolOperations.Agent(ToolTerms.AgentAction.List),
        _                                                          => null,
    });

    static IEnumerable<string> AgentIds(Struct? arguments) =>
        (arguments.Str("id") ?? arguments.Str("target")) is { } one ? [one] : (arguments.Strings("ids") ?? arguments.Strings("targets") ?? []).Where(id => id.Length > 0);
}
