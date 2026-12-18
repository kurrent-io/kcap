using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Tools;

/// Reads the target of a requested operation.
public static class ToolTargets {
    /// Every string an operation's target carries.
    public static IEnumerable<string> Labels(ToolOperation operation) => operation.TargetCase switch {
        ToolOperation.TargetOneofCase.FileRead        => [operation.FileRead.Path],
        ToolOperation.TargetOneofCase.FileChange      => [operation.FileChange.Path, operation.FileChange.To],
        ToolOperation.TargetOneofCase.FileSearch      => Labels(operation.FileSearch),
        ToolOperation.TargetOneofCase.FileList        => Labels(operation.FileList),
        ToolOperation.TargetOneofCase.WebSearchQuery  => [operation.WebSearchQuery],
        ToolOperation.TargetOneofCase.WebFetchUrl     => [operation.WebFetchUrl],
        ToolOperation.TargetOneofCase.ToolSearchQuery => [operation.ToolSearchQuery],
        ToolOperation.TargetOneofCase.SkillName       => [operation.SkillName],
        ToolOperation.TargetOneofCase.TargetMode      => [operation.TargetMode],
        ToolOperation.TargetOneofCase.MediaPath       => [operation.MediaPath],
        ToolOperation.TargetOneofCase.Agent           => operation.Agent.AgentIds,
        ToolOperation.TargetOneofCase.PlanUpdate      => [operation.PlanUpdate.TaskId],
        _                                             => [],
    };

    static IEnumerable<string> Labels(ToolFileQuery query) => [query.Query, query.Path, query.Pattern];

    /// The kind the schema gives a target, or null for an operation with none. A change is an edit, a delete or a move by
    /// its own op.
    public static string? KindOf(ToolOperation operation) => operation.TargetCase switch {
        ToolOperation.TargetOneofCase.FileRead or ToolOperation.TargetOneofCase.MediaPath => AcpToolKind.Read,
        ToolOperation.TargetOneofCase.FileChange                                          => ToolOperations.KindOfChange(operation.FileChange.Op),
        ToolOperation.TargetOneofCase.FileSearch or ToolOperation.TargetOneofCase.FileList
            or ToolOperation.TargetOneofCase.WebSearchQuery or ToolOperation.TargetOneofCase.ToolSearchQuery => AcpToolKind.Search,
        ToolOperation.TargetOneofCase.WebFetchUrl => AcpToolKind.Fetch,
        ToolOperation.TargetOneofCase.TargetMode  => AcpToolKind.SwitchMode,
        ToolOperation.TargetOneofCase.None        => null,
        _                                         => AcpToolKind.Other,
    };
}
