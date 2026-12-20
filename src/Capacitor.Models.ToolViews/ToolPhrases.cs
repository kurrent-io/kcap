using Capacitor.Models.Transcripts.Replay;
using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf.Collections;
using Kurrent.Agent.Schema.Events;
using Target = Kurrent.Agent.Schema.Events.ToolOperation.TargetOneofCase;

namespace Capacitor.Models.ToolViews;

/// Words a call from its typed facts alone.
static class ToolPhrases {
    public static ToolPhrase Of(ToolCallInfo call, ToolEndpoint? endpoint) {
        var operations = call.Operations;
        if (operations.Count > 0 && Operations(operations, call.ToolKind) is { } known) return known;
        if (endpoint is not null) return Endpoint(endpoint.Endpoint);

        return call.ToolKind switch {
            AcpToolKind.Read       => new(ToolRowCategory.Read, "Read", "Reading", "Read", Alone: "a file"),
            AcpToolKind.Edit       => new(ToolRowCategory.Edit, "Edited", "Editing", "Edit", Alone: "a file"),
            AcpToolKind.Delete     => new(ToolRowCategory.Edit, "Deleted", "Deleting", "Delete", Alone: "a file"),
            AcpToolKind.Move       => new(ToolRowCategory.Edit, "Moved", "Moving", "Move", Alone: "a file"),
            AcpToolKind.Search     => new(ToolRowCategory.Search, "Searched", "Searching", "Search"),
            AcpToolKind.Fetch      => new(ToolRowCategory.Fetch, "Fetched", "Fetching", "Fetch", Alone: "a page"),
            AcpToolKind.Execute    => Execution(call.Invocation),
            AcpToolKind.SwitchMode => new(ToolRowCategory.Other, "Switched mode", "Switching mode", "Mode switch"),
            AcpToolKind.Think      => new(ToolRowCategory.Other, "Thought", "Thinking", "Thinking"),
            _                      => new(ToolRowCategory.Other, "Called", "Calling", "Call", call.ToolName.Length > 0 ? call.ToolName : null, "a tool"),
        };
    }

    /// Null for a mixed request, which is shown as the execution it is. A kind with no target says as much as no operation.
    static ToolPhrase? Operations(RepeatedField<ToolOperation> operations, string kind) {
        var targets = operations.Select(o => o.TargetCase).Distinct().ToList();
        if (targets is not [var target] || target == Target.None || kind == AcpToolKind.Execute) return null;

        var first = operations[0];
        return target switch {
            Target.FileRead        => Files(new(ToolRowCategory.Read, "Read", "Reading", "Read"), operations.Select(o => o.FileRead.Path)),
            Target.MediaPath       => Files(new(ToolRowCategory.Read, "Viewed", "Viewing", "View"), operations.Select(o => o.MediaPath)),
            Target.FileChange      => Files(Change(operations), operations.Select(o => o.FileChange.Path)),
            Target.FileSearch      => Search(operations),
            Target.FileList        => operations.Count == 1 && Place(first.FileList) is { } place
                ? new(ToolRowCategory.Search, "Listed files in", "Listing files in", "File listing", place)
                : new(ToolRowCategory.Search, "Listed files", "Listing files", "File listing"),
            Target.WebSearchQuery  => Query(new(ToolRowCategory.WebSearch, "Searched the web for", "Searching the web for", "Web search"), operations.Select(o => o.WebSearchQuery)),
            Target.ToolSearchQuery => Query(new(ToolRowCategory.Search, "Searched the tools for", "Searching the tools for", "Tool search"), operations.Select(o => o.ToolSearchQuery)),
            Target.WebFetchUrl     => Many(new(ToolRowCategory.Fetch, "Fetched", "Fetching", "Fetch"), operations.Select(o => Address(o.WebFetchUrl)), "pages"),
            Target.SkillName       => Many(new(ToolRowCategory.Skill, "Requested skill", "Requesting skill", "Skill request"), operations.Select(o => o.SkillName), "skills"),
            Target.TargetMode      => new(ToolRowCategory.Other, "Switched to", "Switching to", "Mode switch", first.TargetMode),
            Target.Agent           => Agent(first.Agent.Action),
            Target.PlanUpdate      => new(ToolRowCategory.Plan, "Updated the plan", "Updating the plan", "Plan update"),
            Target.UserQuestion    => first.UserQuestion.QuestionCount > 1
                ? new(ToolRowCategory.Question, "Asked", "Asking", "Question", $"{first.UserQuestion.QuestionCount} questions")
                : new(ToolRowCategory.Question, "Asked a question", "Asking a question", "Question"),
            _ => null,
        };
    }

    static ToolPhrase Change(IReadOnlyList<ToolOperation> operations) => operations.Select(o => o.FileChange.Op).Distinct().ToList() switch {
        [ToolTerms.Change.Write]  => new(ToolRowCategory.Edit, "Wrote", "Writing", "Write"),
        [ToolTerms.Change.Create] => new(ToolRowCategory.Edit, "Created", "Creating", "Create"),
        [ToolTerms.Change.Delete] => new(ToolRowCategory.Edit, "Deleted", "Deleting", "Delete"),
        [ToolTerms.Change.Move]   => new(ToolRowCategory.Edit, "Moved", "Moving", "Move"),
        _                         => new(ToolRowCategory.Edit, "Edited", "Editing", "Edit"),
    };

    static ToolPhrase Search(IReadOnlyList<ToolOperation> operations) {
        var phrase = Query(new(ToolRowCategory.Search, "Searched for", "Searching for", "Search"), operations.Select(o => o.FileSearch.Query));
        return operations.Count == 1 && Place(operations[0].FileSearch) is { } place ? phrase with { Target = $"{phrase.Target} in {place}" } : phrase;
    }

    static string? Place(ToolFileQuery query) => query.Path.Length > 0 ? query.Path : query.Pattern.Length > 0 ? query.Pattern : null;

    static ToolPhrase Agent(string action) => action switch {
        ToolTerms.AgentAction.Spawn   => new(ToolRowCategory.Agent, "Started an agent", "Starting an agent", "Agent start"),
        ToolTerms.AgentAction.Message => new(ToolRowCategory.Agent, "Messaged an agent", "Messaging an agent", "Agent message"),
        ToolTerms.AgentAction.List    => new(ToolRowCategory.Agent, "Listed the agents", "Listing the agents", "Agent listing"),
        ToolTerms.AgentAction.Wait    => new(ToolRowCategory.Agent, "Waited for an agent", "Waiting for an agent", "Agent wait"),
        ToolTerms.AgentAction.Resume  => new(ToolRowCategory.Agent, "Resumed an agent", "Resuming an agent", "Agent resume"),
        ToolTerms.AgentAction.Close   => new(ToolRowCategory.Agent, "Closed an agent", "Closing an agent", "Agent close"),
        _                       => new(ToolRowCategory.Agent, "Used an agent", "Using an agent", "Agent request"),
    };

    static ToolPhrase Execution(ToolInvocation? invocation) =>
        invocation?.Via != ToolTerms.Via.Code ? new(ToolRowCategory.Command, "Ran a command", "Running a command", "Command")
        : LanguageName(invocation.Language) is { } language ? new(ToolRowCategory.Command, $"Ran {language}", $"Running {language}", $"{language} run")
        : new(ToolRowCategory.Command, "Ran a script", "Running a script", "Script");

    static string? LanguageName(string language) => language.ToLowerInvariant() switch {
        ""                         => null,
        "javascript" or "js"       => "JavaScript",
        "typescript" or "ts"       => "TypeScript",
        "python" or "py"           => "Python",
        "powershell" or "pwsh"     => "PowerShell",
        _                          => language,
    };

    static ToolPhrase Endpoint(ToolMcpEndpoint endpoint) => endpoint.Method switch {
        ToolTerms.McpMethod.ReadResource  => new(ToolRowCategory.Mcp, "Read resource", "Reading resource", "Resource read", endpoint.ResourceUri),
        ToolTerms.McpMethod.ListResources => new(ToolRowCategory.Mcp, "Listed the resources of", "Listing the resources of", "Resource listing", NullIfEmpty(endpoint.Server), "MCP servers"),
        ToolTerms.McpMethod.GetPrompt     => new(ToolRowCategory.Mcp, "Got prompt", "Getting prompt", "Prompt", endpoint.PromptName),
        ToolTerms.McpMethod.ListPrompts   => new(ToolRowCategory.Mcp, "Listed the prompts of", "Listing the prompts of", "Prompt listing", NullIfEmpty(endpoint.Server), "MCP servers"),
        _                                 => new(ToolRowCategory.Mcp, "Called", "Calling", "Call", Name(endpoint)),
    };

    public static string Name(ToolMcpEndpoint endpoint) =>
        string.Join('.', ((string[])[endpoint.Server, endpoint.HasTool ? endpoint.Tool : endpoint.Method]).Where(p => p.Length > 0));

    static string? NullIfEmpty(string text) => text.Length > 0 ? text : null;

    /// The address without the scheme a reader knows.
    static string Address(string url) => url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? url["https://".Length..] : url;

    static ToolPhrase Files(ToolPhrase phrase, IEnumerable<string> paths) => Many(phrase, paths, "files");

    static ToolPhrase Query(ToolPhrase phrase, IEnumerable<string> queries) => Many(phrase, queries, "queries") with { Files = 0 };

    static ToolPhrase Many(ToolPhrase phrase, IEnumerable<string> targets, string what) =>
        targets.Distinct(StringComparer.Ordinal).ToList() is var distinct && distinct is [var only]
            ? phrase with { Target = only, Files = 1 }
            : phrase with { Target = $"{distinct.Count} {what}", Files = distinct.Count };
}
