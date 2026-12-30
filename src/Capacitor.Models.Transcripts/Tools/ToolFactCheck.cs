using System.Text.Json;
using Capacitor.Models.Transcripts.Replay;
using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Tools;

/// Checks what the schema's types cannot: that the parts of a tool fact agree with each other, name things that exist and
/// claim nothing a recorder cannot know. It reads only the typed fields, so a payload without any always passes.
/// Vocabularies stay open: a word it does not know is fine, an empty one is not.
///
/// It also refuses an endpoint's `server_key`, which groups calls across installations. Only a verified binding can supply
/// one, and no recorder has any, so one that arrives is a guess or a forgery.
public static class ToolFactCheck {
    /// A short reason for the first fault, fit for a log or a metric: it never quotes the payload. Null when there is none.
    public static string? Fault(object payload, Guid eventId) => payload switch {
        AssistantToolCallsGenerated p                  => Calls(p, eventId),
        ToolResultReceived p                           => Result(p, eventId),
        ToolProgressReported p                         => p.CallId.Length == 0 ? "call_id" : p.Timestamp is null ? "timestamp" : null,
        ToolResultAmended p                            => Amendment(p, eventId),
        Kurrent.Agent.Schema.Events.UsageApplied p     => Usage(p, eventId),
        InterruptIssued p                              => Interrupt(p),
        _                                              => null,
    };

    static string? Calls(AssistantToolCallsGenerated payload, Guid eventId) {
        var added = 0;
        for (var slot = 0; slot < payload.ToolCalls.Count; slot++) {
            var call = payload.ToolCalls[slot];
            if (Call(call) is { } fault) return fault;
            if (call.Invocation?.Mcp is { HasServerKey: true }) return "server_key";
            if (call.Invocation?.ParentCall is { } parent && parent.CallIndex >= slot && IsEvent(parent.CallEventId, eventId)) return "parent_call";
            if (!IsPair(call.Extensions, PairEvidence.Result, call.CallId, eventId)) return PairEvidence.Result;

            added += ToolBudget.Added(call);
        }

        return added > ToolBudget.MaxAddedBytes ? "size" : null;
    }

    /// The same for one call, which a reader holds without the rest of its event.
    public static string? Call(ToolCallInfo call) =>
        First(call.Operations, Operation)
     ?? (call.Operations.Count(o => o.TargetCase == ToolOperation.TargetOneofCase.FileChange) > ToolBudget.MaxFileChanges ? "file_changes" : null)
     ?? (call.Invocation is { } invocation ? Invocation(call, invocation) ?? Operations(call, invocation) : null)
     ?? Kind(call);

    /// What a command or a script asks for is only in its text: a command's can be read again, a script's never. One that
    /// nothing was read from may do anything, so no kind but `execute` is true of it.
    static string? Operations(ToolCallInfo call, ToolInvocation invocation) => invocation.Via switch {
        ToolTerms.Via.Shell or ToolTerms.Via.Code when call.Operations.Count == 0 => call.HasToolKind && call.ToolKind != AcpToolKind.Execute ? "tool_kind" : null,
        ToolTerms.Via.Shell => ShellCallCheck.Operations(call),
        ToolTerms.Via.Code  => "operations",
        _                   => null,
    };

    static string? Invocation(ToolCallInfo call, ToolInvocation invocation) {
        if (invocation.HasVia && invocation.Via.Length == 0) return "via";
        if (invocation.HasActor && invocation.Actor.Length == 0) return "actor";
        if (invocation.HasLanguage && invocation.Language.Length == 0) return "language";
        if (invocation.HasWorkingDirectory && (invocation.WorkingDirectory.Length == 0 || ToolBudget.IsLong(invocation.WorkingDirectory))) return "working_directory";
        if (invocation.Mcp is { } mcp && Endpoint(mcp) is { } fault) return fault;
        if (invocation.ParentCall is { } parent && !(parent is { HasCallEventId: true, HasCallIndex: true } && Names(parent.CallEventId, out _))) return "parent_call";
        if (invocation.Inputs.Count > ToolBudget.MaxInputs) return "inputs";

        return First(invocation.Inputs, input => Input(call, input)) ?? (invocation.Inputs.Count > 0 && RanTextCheck.IsHidden(call) ? "inputs" : null);
    }

    /// The text of an input is part of the arguments, so a reference that resolves to nothing would show nothing.
    static string? Input(ToolCallInfo call, ToolInputRef input) =>
        input.Role.Length == 0 ? "input_role"
        : input.HasOperationIndex && input.OperationIndex >= call.Operations.Count ? "operation_index"
        : ToolInputPointer.Text(call.Arguments, input.ArgumentPointer, input.Role) is null ? "argument_pointer"
        : RanTextCheck.Input(call, input);

    static string? Operation(ToolOperation operation) {
        if (operation.ToolKind.Length == 0) return "operation_kind";
        if (ToolTargets.Labels(operation).Any(ToolBudget.IsLong)) return "target_length";
        if (Target(operation) is { } fault) return fault;

        return ToolTargets.KindOf(operation) is { } kind && kind != operation.ToolKind ? "operation_kind" : null;
    }

    static string? Target(ToolOperation operation) => operation.TargetCase switch {
        ToolOperation.TargetOneofCase.FileRead => operation.FileRead is { Path.Length: > 0 } and not { HasFirstLine: true, FirstLine: 0 } and not { HasLimit: true, Limit: 0 } ? null : "file_read",
        ToolOperation.TargetOneofCase.FileChange      => Change(operation.FileChange),
        ToolOperation.TargetOneofCase.FileSearch      => operation.FileSearch.Query.Length > 0 ? null : "file_search",
        ToolOperation.TargetOneofCase.FileList        => operation.FileList.HasQuery ? "file_list" : null,
        ToolOperation.TargetOneofCase.Agent           => operation.Agent.Action.Length > 0 && operation.Agent.AgentIds.All(id => id.Length > 0) ? null : "agent",
        ToolOperation.TargetOneofCase.PlanUpdate      => operation.PlanUpdate.Action.Length > 0 ? null : "plan_update",
        ToolOperation.TargetOneofCase.UserQuestion    => operation.UserQuestion is { HasQuestionCount: true, QuestionCount: 0 } ? "user_question" : null,
        ToolOperation.TargetOneofCase.None            => null,
        _                                             => ToolTargets.Labels(operation).All(l => l.Length > 0) ? null : "target",
    };

    /// Only a move has a destination, and it always has one.
    static string? Change(ToolFileChange change) =>
        change.Path.Length > 0
     && change.Op is ToolTerms.Change.Write or ToolTerms.Change.Create or ToolTerms.Change.Edit or ToolTerms.Change.Delete or ToolTerms.Change.Move
     && change.Op == ToolTerms.Change.Move == change.HasTo && !(change.HasTo && change.To.Length == 0)
            ? null
            : "file_change";

    /// A reader that knows only the call's kind must not take one that can write for a read, so a mixed call is an
    /// `execute`, or an `edit` when every part of it changes a file. The parts a partial call leaves out count too.
    static string? Kind(ToolCallInfo call) {
        if (call.Operations.Count == 0) return null;

        var kind = call.Operations[0].ToolKind;
        var same = call.Operations.All(o => o.ToolKind == kind);
        if (same && call.ToolKind == kind) return null;

        return (!same || call.Invocation is { Partial: true })
            && (call.ToolKind == AcpToolKind.Execute || call.ToolKind == AcpToolKind.Edit && call.Operations.All(ToolOperations.IsChange)) ? null : "tool_kind";
    }

    static string? Endpoint(ToolMcpEndpoint mcp) {
        if (mcp.HasProvenance && mcp.Provenance.Length == 0) return "provenance";
        if (mcp.HasServer && mcp.Server.Length == 0 || mcp.HasTool && mcp.Tool.Length == 0) return "mcp";

        var isCall = !mcp.HasMethod || mcp.Method == ToolTerms.McpMethod.CallTool;
        var named = mcp.Method switch {
            _ when isCall                                                    => mcp is { HasServer: true, HasTool: true },
            ToolTerms.McpMethod.ReadResource                                 => mcp.ResourceUri.Length > 0 && !mcp.HasTool,
            ToolTerms.McpMethod.GetPrompt                                    => mcp.PromptName.Length > 0 && !mcp.HasTool,
            ToolTerms.McpMethod.ListResources or ToolTerms.McpMethod.ListPrompts => !mcp.HasTool,
            _                                                                => mcp.Method.Length > 0,
        };
        return named ? null : "mcp";
    }

    static string? Result(ToolResultReceived payload, Guid eventId) {
        if (!IsPair(payload.Extensions, PairEvidence.Call, payload.CallId, eventId)) return PairEvidence.Call;
        if (payload.HasOutcome && payload.Outcome.Length == 0) return "outcome";
        if (payload.HasOrigin && payload.Origin.Length == 0) return "origin";
        if (payload.Details is not { } details) return null;

        return details.Mcp is { HasServerKey: true } ? "server_key" : Details(details, payload.HasOutcome ? payload.Outcome : null, payload.Result) ?? Size(details);
    }

    /// Of what one event adds. A result with its corrections can come to more.
    static string? Size(ToolResultDetails details) => ToolBudget.Added(details) > ToolBudget.MaxAddedBytes ? "size" : null;

    /// The same for a result's details, beside the outcome and the body they describe.
    public static string? Details(ToolResultDetails details, string? outcome, string body) =>
        Details(details, outcome)
     ?? (details.McpResult is { BodyFormat: ToolTerms.CallToolResult } && !IsJsonObject(body) ? "body_format" : null);

    static string? Details(ToolResultDetails details, string? outcome) {
        if (details.Mcp is { } mcp && Endpoint(mcp) is { } fault) return fault;
        if (details.McpResult is { } result) {
            if (result.HasErrorKind && result.ErrorKind.Length == 0) return "error_kind";
            if (result.HasBodyFormat && result.BodyFormat.Length == 0) return "body_format";
            if ((result.IsError || result.HasErrorKind) && outcome is not (null or ToolTerms.Outcome.Failed)) return "is_error";
            if (result is { HasIsError: true, ErrorKind: ToolTerms.McpError.Protocol or ToolTerms.McpError.Transport }) return "is_error";
        }

        return details.AppliedChanges is { } changes && First(changes.Items, Change) is not null ? "applied_changes" : null;
    }

    static string? Amendment(ToolResultAmended payload, Guid eventId) {
        if (!Names(payload.TargetEventId, out var target) || target == eventId) return "target_event_id";
        if (payload.Timestamp is null) return "timestamp";
        if (payload.Extensions.ContainsKey(PairEvidence.Slug)) return PairEvidence.Call;
        if (payload.HasOutcome && payload.Outcome.Length == 0) return "outcome";

        var details = payload.Details is { } d && d.CalculateSize() > 0;
        if (!payload.HasOutcome && !details && payload.Extensions.Count == 0) return "empty_amendment";

        if (!details) return null;

        return payload.Details.Mcp is { HasServerKey: true } ? "server_key" : Details(payload.Details, payload.HasOutcome ? payload.Outcome : null) ?? Size(payload.Details);
    }

    static string? Usage(Kurrent.Agent.Schema.Events.UsageApplied payload, Guid eventId) {
        if (payload.Timestamp is null) return "timestamp";
        if (payload.Usage is not { } usage) return "usage";
        if (usage.InputTokens < 0 || usage.OutputTokens < 0 || usage.TotalTokens < 0 || usage.CachedInputTokens < 0 || usage.ReasoningTokens < 0) return "usage";

        var targets = new HashSet<Guid>();
        foreach (var target in payload.Targets)
            if (!Names(target.EventId, out var id) || id == eventId || !targets.Add(id)) return "usage_target";

        if (payload.Targets.Count(t => !t.IsEcho) != 1) return "usage_target";

        return Guid.TryParse(payload.AnchorEventId, out var anchor) && targets.Contains(anchor) ? null : "usage_anchor";
    }

    static string? Interrupt(InterruptIssued payload) {
        if (payload.HasCallId && payload.CallId.Length == 0) return "call_id";
        if (payload.HasCallEventId != payload.HasCallIndex || payload.HasCallEventId && !Names(payload.CallEventId, out _)) return "call_event_id";
        if (!AreDistinct(payload.Questions.Select(q => q.Id))) return "questions";

        return payload.Questions.All(q => AreDistinct(q.Options.Select(o => o.Id))) ? null : "questions";
    }

    static bool AreDistinct(IEnumerable<string> ids) {
        var seen = new HashSet<string>();
        return ids.All(id => id.Length > 0 && seen.Add(id));
    }

    /// Only a result can say that it names none: a call without one before it says nothing. Two records that share no more
    /// than the lack of a call id are not a pair.
    static bool IsPair(MapField<string, Struct> extensions, string field, string callId, Guid eventId) {
        if (!extensions.TryGetValue(PairEvidence.Slug, out var block)) return true;
        if (callId.Length == 0 || block.Fields.Count != 1 || block.Value(field) is not { HasStringValue: true } named) return false;

        return named.StringValue.Length == 0 ? field == PairEvidence.Call : Names(named.StringValue, out var id) && id != eventId;
    }

    /// No event has the empty id, and a reader takes it for a reference that names nothing.
    static bool Names(string text, out Guid id) => Guid.TryParse(text, out id) && id != Guid.Empty;

    static bool IsEvent(string id, Guid eventId) => Guid.TryParse(id, out var parsed) && parsed == eventId;

    /// All a body has to be for a correction to call it an MCP answer, so a checker can keep this of it and not its text.
    public static bool IsJsonObject(string text) {
        if (!text.AsSpan().TrimStart().StartsWith('{')) return false;

        try {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        } catch (JsonException) {
            return false;
        }
    }

    static string? First<T>(IEnumerable<T> items, Func<T, string?> check) => items.Select(check).FirstOrDefault(fault => fault is not null);
}
