using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Tools;

/// Builds the typed operations a call requests, each with the kind its target takes.
public static class ToolOperations {
    public static ToolOperation Of(string kind) => new() { ToolKind = kind };

    /// The range is one-based lines. A source that counts in another unit leaves it out.
    public static ToolOperation Read(string path, long? firstLine = null, long? limit = null) {
        var read = new ToolFileRead { Path = path };
        if (Count(firstLine) is { } first) read.FirstLine = first;
        if (Count(limit) is { } lines) read.Limit         = lines;
        return new() { ToolKind = AcpToolKind.Read, FileRead = read };
    }

    public static ToolOperation ViewMedia(string path) => new() { ToolKind = AcpToolKind.Read, MediaPath = path };

    public static ToolOperation Change(string op, string path, string? to = null) =>
        new() { ToolKind = KindOfChange(op), FileChange = FileChange(op, path, to) };

    public static ToolFileChange FileChange(string op, string path, string? to = null) {
        var change = new ToolFileChange { Op = op, Path = path };
        if (to is not null) change.To = to;
        return change;
    }

    public static string KindOfChange(string op) => op switch {
        ToolTerms.Change.Delete => AcpToolKind.Delete,
        ToolTerms.Change.Move   => AcpToolKind.Move,
        _                       => AcpToolKind.Edit,
    };

    public static bool IsChange(ToolOperation operation) => operation.ToolKind is AcpToolKind.Edit or AcpToolKind.Delete or AcpToolKind.Move;

    public static ToolOperation SearchFiles(string query, string? path = null, string? pattern = null) {
        var search = Query(path, pattern);
        search.Query = query;
        return new() { ToolKind = AcpToolKind.Search, FileSearch = search };
    }

    public static ToolOperation ListFiles(string? path = null, string? pattern = null) =>
        new() { ToolKind = AcpToolKind.Search, FileList = Query(path, pattern) };

    public static ToolOperation SearchWeb(string query) => new() { ToolKind = AcpToolKind.Search, WebSearchQuery = query };

    public static ToolOperation SearchTools(string query) => new() { ToolKind = AcpToolKind.Search, ToolSearchQuery = query };

    public static ToolOperation Fetch(string url) => new() { ToolKind = AcpToolKind.Fetch, WebFetchUrl = url };

    public static ToolOperation SwitchMode(string mode) => new() { ToolKind = AcpToolKind.SwitchMode, TargetMode = mode };

    public static ToolOperation Skill(string name) => new() { ToolKind = AcpToolKind.Other, SkillName = name };

    public static ToolOperation Agent(string action, params IEnumerable<string> agentIds) {
        var agent = new ToolAgentAction { Action = action };
        agent.AgentIds.AddRange(agentIds);
        return new() { ToolKind = AcpToolKind.Other, Agent = agent };
    }

    public static ToolOperation Plan(string action, string? taskId = null) {
        var plan = new ToolPlanUpdate { Action = action };
        if (taskId is { Length: > 0 }) plan.TaskId = taskId;
        return new() { ToolKind = AcpToolKind.Other, PlanUpdate = plan };
    }

    public static ToolOperation AskUser(int questions) {
        var question = new ToolUserQuestion();
        if (questions > 0) question.QuestionCount = (uint)questions;
        return new() { ToolKind = AcpToolKind.Other, UserQuestion = question };
    }

    static ToolFileQuery Query(string? path, string? pattern) {
        var query = new ToolFileQuery();
        if (path is { Length: > 0 }) query.Path       = path;
        if (pattern is { Length: > 0 }) query.Pattern = pattern;
        return query;
    }

    static uint? Count(long? value) => value is > 0 and <= uint.MaxValue ? (uint)value.Value : null;
}
