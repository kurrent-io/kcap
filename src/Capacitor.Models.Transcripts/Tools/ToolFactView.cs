using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Tools;

/// What a reader may show of a recorded call or result. Typed facts that contradict each other or point at nothing are
/// left out, part by part, down to the recorded name, arguments and body, which always stay.
public static class ToolFactView {
    /// The call itself when nothing is wrong with it, else a copy marked partial.
    public static ToolCallInfo Of(ToolCallInfo recorded) {
        if (ToolFactCheck.Call(recorded) is not { } fault) return recorded;

        var call = recorded.Clone();
        for (string? next = fault; next is not null; next = ToolFactCheck.Call(call))
            if (!Drop(call, next)) {
                call.Operations.Clear();
                call.Invocation = null;
                call.ClearToolKind();
                break;
            }

        (call.Invocation ??= new()).Partial = true;
        return call;
    }

    static bool Drop(ToolCallInfo call, string fault) {
        var invocation = call.Invocation;
        switch (fault) {
            case "via" when invocation is not null: invocation.ClearVia(); return true;
            case "actor" when invocation is not null: invocation.ClearActor(); return true;
            case "language" when invocation is not null: invocation.ClearLanguage(); return true;
            case "working_directory" when invocation is not null: invocation.ClearWorkingDirectory(); return true;
            case "parent_call" when invocation is not null: invocation.ParentCall = null; return true;
            case "mcp" or "provenance" when invocation is not null: invocation.Mcp = null; return true;

            case "input_role" or "operation_index" or "argument_pointer" or "inputs" when invocation is { Inputs.Count: > 0 }:
                invocation.Inputs.Clear();
                // What a command asks for was read from its text, so without the text there is nothing to check it against.
                if (invocation.Via is ToolTerms.Via.Shell or ToolTerms.Via.Code) DropOperations(call);
                return true;

            case "tool_kind" when call.Operations.Count > 0:
                DropOperations(call);
                return true;

            case "tool_kind":
                call.ToolKind = AcpToolKind.Execute;
                return true;

            default:
                if (call.Operations.Count == 0) return false;
                DropOperations(call);
                return true;
        }
    }

    /// The kind goes with them: it was theirs, and a call that may write must not go on looking like a read.
    static void DropOperations(ToolCallInfo call) {
        if (call.Operations.Count == 0) return;

        call.Operations.Clear();
        if (call.Invocation?.Via is ToolTerms.Via.Shell or ToolTerms.Via.Code) call.ToolKind = AcpToolKind.Execute;
        else call.ClearToolKind();
        if (call.Invocation is not { } invocation) return;

        for (var i = invocation.Inputs.Count - 1; i >= 0; i--)
            if (invocation.Inputs[i].HasOperationIndex) invocation.Inputs.RemoveAt(i);
    }

    /// The details themselves when nothing is wrong with them, else a copy marked partial. <paramref name="outcome"/> is
    /// the result's, which wins over a flag that denies it.
    public static ToolResultDetails? Of(ToolResultDetails? recorded, string? outcome, string body) {
        if (recorded is null || ToolFactCheck.Details(recorded, outcome, body) is not { } fault) return recorded;

        var details = recorded.Clone();
        for (string? next = fault; next is not null; next = ToolFactCheck.Details(details, outcome, body)) {
            if (next is "mcp" or "provenance" && details.Mcp is not null) details.Mcp = null;
            else if (next is "error_kind" or "body_format" or "is_error" && details.McpResult is not null) details.McpResult = null;
            else if (details.AppliedChanges is not null) details.AppliedChanges = null;
            else return null;
        }

        details.Partial = true;
        return details;
    }
}
