using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.OpenCode;

/// What an OpenCode tool call asks for. v1 names a file `filePath` and v2 `path`.
static class OpenCodeToolRequests {
    public static ToolRequest Of(string name, Struct? arguments) {
        var path = arguments.Str("path") ?? arguments.Str("filePath");

        return name switch {
            // OpenCode has counted `offset` from zero and from one, and a call does not say which.
            "read"       => Native(name, path is null ? null : ToolOperations.Read(path, limit: arguments.Value("offset") is null ? arguments.Num("limit") : null)),
            "write"      => Native(name, Change(ToolTerms.Change.Write, path)) with { Inputs = arguments.Str("content") is null ? [] : [ToolRequest.Input(ToolTerms.Input.Content, "content")] },
            "edit" or "multiedit" => Native(name, Change(ToolTerms.Change.Edit, path)),
            "patch" or "apply_patch" => ToolRequest.Patch(arguments.Str("patchText"), "patchText"),
            "bash" or "shell" => arguments.Str("command") is { } command ? ToolRequest.Shell(command, "command", arguments.Str("workdir")) : new(AcpToolKind.Execute, ToolTerms.Via.Shell),
            "grep"       => Native(name, arguments.Str("pattern") is { } query ? ToolOperations.SearchFiles(query, path, arguments.Str("include")) : null),
            "glob"       => Native(name, arguments.Str("pattern") is { } glob ? ToolOperations.ListFiles(path, glob) : null),
            "list"       => Native(name, ToolOperations.ListFiles(path)),
            "webfetch"   => Native(name, arguments.Str("url") is { } url ? ToolOperations.Fetch(url) : null),
            "websearch" or "codesearch" => ToolRequest.Native(AcpToolKind.Search, arguments.Str("query") is { } query ? ToolOperations.SearchWeb(query) : null),
            "task" or "subagent" => Native(name, Agent(arguments)),
            "skill"      => Native(name, arguments.Str("name") is { } skill ? ToolOperations.Skill(skill) : null),
            "todowrite"  => Native(name, ToolOperations.Plan(ToolTerms.Plan.Replace)),
            "question"   => Native(name, ToolOperations.AskUser(arguments.Arr("questions")?.Count ?? 0)),
            // An MCP tool arrives as `server_tool`, which no rule can split: either part can hold an underscore.
            _            => ToolRequest.Opaque(OpenCodeToolKinds.Of(name)),
        };
    }

    /// A call that names a session it started before goes on with that one.
    static ToolOperation Agent(Struct? arguments) =>
        (arguments.Str("sessionID") ?? arguments.Str("task_id")) is { } existing
            ? ToolOperations.Agent(ToolTerms.AgentAction.Message, existing)
            : ToolOperations.Agent(ToolTerms.AgentAction.Spawn);

    static ToolRequest Native(string name, params IReadOnlyList<ToolOperation?> operations) => ToolRequest.Native(OpenCodeToolKinds.Of(name), operations);

    static ToolOperation? Change(string op, string? path) => path is null ? null : ToolOperations.Change(op, path);
}
