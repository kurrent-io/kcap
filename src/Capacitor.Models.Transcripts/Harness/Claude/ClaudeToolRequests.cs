using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Claude;

/// What a Claude tool call asks for, from the argument names Claude Code's own tools take.
static class ClaudeToolRequests {
    public static ToolRequest Of(string name, Struct? arguments) => name switch {
        "Read"         => Native(name, arguments.Str("file_path") is { } path ? ToolOperations.Read(path, arguments.Num("offset"), arguments.Num("limit")) : null),
        "NotebookRead" => Native(name, arguments.Str("notebook_path") is { } path ? ToolOperations.Read(path) : null),
        "Write"        => Native(name, Change(ToolTerms.Change.Write, arguments.Str("file_path"))) with { Inputs = Content(arguments, "content") },
        "Edit" or "MultiEdit" => Native(name, Change(ToolTerms.Change.Edit, arguments.Str("file_path"))),
        "NotebookEdit" => Native(name, Change(ToolTerms.Change.Edit, arguments.Str("notebook_path"))),
        "Bash"         => arguments.Str("command") is { } command ? ToolRequest.Shell(command, "command") : ToolRequest.Native(AcpToolKind.Execute),
        "PowerShell"   => arguments.Str("command") is not null ? ToolRequest.PowerShell("command") : ToolRequest.Native(AcpToolKind.Execute),
        "Grep"         => Native(name, arguments.Str("pattern") is { } query ? ToolOperations.SearchFiles(query, arguments.Str("path"), arguments.Str("glob")) : null),
        "Glob"         => Native(name, arguments.Str("pattern") is { } glob ? ToolOperations.ListFiles(arguments.Str("path"), glob) : null),
        "LS"           => Native(name, ToolOperations.ListFiles(arguments.Str("path"))),
        "WebFetch"     => Native(name, arguments.Str("url") is { } url ? ToolOperations.Fetch(url) : null),
        "WebSearch"    => ToolRequest.Native(AcpToolKind.Search, arguments.Str("query") is { } query ? ToolOperations.SearchWeb(query) : null),
        "ToolSearch"   => ToolRequest.Native(AcpToolKind.Search, arguments.Str("query") is { } query ? ToolOperations.SearchTools(query) : null),
        "Skill"        => Native(name, (arguments.Str("skill") ?? arguments.Str("command")) is { } skill ? ToolOperations.Skill(skill) : null),
        "Task" or "Agent" => Native(name, arguments.Str("resume") is { } agent
            ? ToolOperations.Agent(ToolTerms.AgentAction.Resume, agent)
            : ToolOperations.Agent(ToolTerms.AgentAction.Spawn)),
        "SendMessage"  => Native(name, ToolOperations.Agent(ToolTerms.AgentAction.Message)),
        "TodoWrite"    => Native(name, ToolOperations.Plan(ToolTerms.Plan.Replace)),
        "TaskCreate"   => Native(name, ToolOperations.Plan(ToolTerms.Plan.Create)),
        "TaskUpdate"   => Native(name, ToolOperations.Plan(ToolTerms.Plan.Update, arguments.Str("taskId"))),
        "EnterPlanMode" => ToolRequest.Native(AcpToolKind.SwitchMode, ToolOperations.SwitchMode("plan")),
        "ExitPlanMode" => ToolRequest.Native(AcpToolKind.SwitchMode),
        "AskUserQuestion" => Native(name, ToolOperations.AskUser(arguments.Arr("questions")?.Count ?? 0)),
        "ListMcpResourcesTool" => ToolRequest.McpCall(McpEndpoints.ResourceList(arguments.Str("server"))),
        "ReadMcpResourceTool" => arguments.Str("server") is { } server && arguments.Str("uri") is { } uri
            ? ToolRequest.McpCall(McpEndpoints.Resource(server, uri)) with { Kind = AcpToolKind.Read }
            : ToolRequest.Native(AcpToolKind.Read),
        _ when McpEndpoints.IsQualified(name) => ToolRequest.McpCall(McpEndpoints.Parse(name)),
        _              => Native(name),
    };

    static ToolRequest Native(string name, params IReadOnlyList<ToolOperation?> operations) => ToolRequest.Native(ClaudeToolKinds.Of(name), operations);

    static ToolOperation? Change(string op, string? path) => path is null ? null : ToolOperations.Change(op, path);

    static IReadOnlyList<ToolInputRef> Content(Struct? arguments, string key) =>
        arguments.Str(key) is null ? [] : [ToolRequest.Input(ToolTerms.Input.Content, key)];
}
