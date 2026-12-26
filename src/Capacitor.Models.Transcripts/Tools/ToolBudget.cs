using System.Text;
using Google.Protobuf;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Tools;

/// Bounds what normalisation adds to one event. A detail that does not fit is left out whole and its call or result is
/// marked partial; no value is clipped, and what the harness recorded is never touched.
public static class ToolBudget {
    public const int MaxAddedBytes   = 8 * 1024;
    public const int MaxInputs       = 64;
    public const int MaxFileChanges  = 32;
    public const int MaxTargetLength = 1024;

    static readonly JsonFormatter Formatter = new(JsonFormatter.Settings.Default.WithPreserveProtoFieldNames(true));

    public static void Fit(AssistantToolCallsGenerated calls) {
        for (var i = 0; i < calls.ToolCalls.Count; i++) {
            Fit(calls.ToolCalls[i]);
            // A call a server would refuse holds up every event behind it.
            calls.ToolCalls[i] = ToolFactView.Of(calls.ToolCalls[i]);
        }

        var sizes = calls.ToolCalls.Select(Added).ToArray();
        while (sizes.Sum() > MaxAddedBytes) {
            var largest = Array.IndexOf(sizes, sizes.Max());
            var call    = calls.ToolCalls[largest];
            Cut(call);
            MarkPartial(call);
            var size = Added(call);
            if (size == sizes[largest]) return;
            sizes[largest] = size;
        }
    }

    /// Applied changes are cut from the end; the list then no longer claims to be all of them.
    public static void Fit(ToolResultDetails details) {
        if (details.Mcp is not null && Added(With(details, [])) > MaxAddedBytes) {
            details.Mcp     = null;
            details.Partial = true;
        }

        if (details.AppliedChanges is not { } changes) return;

        var fits = changes.Items.Where(c => !IsLong(c.Path) && !IsLong(c.To)).ToList();
        while (fits.Count > 0 && Added(With(details, fits)) > MaxAddedBytes) fits.RemoveRange(fits.Count / 2, fits.Count - fits.Count / 2);
        if (fits.Count == changes.Items.Count) return;

        details.Partial = true;
        // An empty list would report that nothing changed.
        if (fits.Count == 0) details.AppliedChanges = null;
        else details.AppliedChanges                 = new() { Items = { fits } };
    }

    public static bool IsLong(string label) => label.Length > MaxTargetLength;

    /// What the typed fields add to a call, as they go on the wire.
    public static int Added(ToolCallInfo call) => Size(call.Invocation) + call.Operations.Sum(Size);

    public static int Added(ToolResultDetails details) => Size(details);

    static ToolResultDetails With(ToolResultDetails details, IReadOnlyCollection<ToolFileChange> changes) {
        var kept = details.Clone();
        if (changes.Count < (details.AppliedChanges?.Items.Count ?? 0)) kept.Partial = true;
        kept.AppliedChanges = changes.Count > 0 ? new() { Items = { changes } } : null;
        return kept;
    }

    static int Size(IMessage? message) => message is null ? 0 : Encoding.UTF8.GetByteCount(Formatter.Format(message));

    static void Fit(ToolCallInfo call) {
        var partial = false;

        for (var i = 0; i < call.Operations.Count; i++) {
            if (!ToolTargets.Labels(call.Operations[i]).Any(IsLong)) continue;

            partial = true;
            if (call.Invocation?.Via == ToolTerms.Via.Shell) KeepOperations(call, 0);
            else call.Operations[i] = ToolOperations.Of(call.Operations[i].ToolKind);
        }

        var changes = 0;
        for (var i = 0; i < call.Operations.Count; i++) {
            if (call.Operations[i].TargetCase != ToolOperation.TargetOneofCase.FileChange || ++changes <= MaxFileChanges) continue;
            KeepOperations(call, i);
            partial = true;
            break;
        }

        if (call.Invocation is { } invocation) {
            if (IsLong(invocation.WorkingDirectory)) {
                invocation.ClearWorkingDirectory();
                partial = true;
            }

            if (invocation.Inputs.Count > MaxInputs) {
                KeepInputs(invocation, MaxInputs);
                partial = true;
            }
        }

        if (partial) MarkPartial(call);
    }

    /// Takes away some of what a call adds, until only the mark is left.
    static void Cut(ToolCallInfo call) {
        if (call.Operations.Count > 0) KeepOperations(call, call.Operations.Count / 2);
        else if (call.Invocation is { Inputs.Count: > 0 } read) KeepInputs(read, read.Inputs.Count / 2);
        else if (call.Invocation is { Mcp: not null } sent) sent.Mcp = null;
        else call.Invocation = null;
    }

    static void MarkPartial(ToolCallInfo call) => (call.Invocation ??= new()).Partial = true;

    /// An operation's references go with it: an index left behind would name another operation, or none. A command keeps
    /// all of its operations or none, since some of them would pass for everything it does.
    static void KeepOperations(ToolCallInfo call, int count) {
        if (call.Invocation?.Via == ToolTerms.Via.Shell) (count, call.ToolKind) = (0, AcpToolKind.Execute);

        while (call.Operations.Count > count) call.Operations.RemoveAt(call.Operations.Count - 1);
        if (call.Invocation is not { } invocation) return;

        for (var i = invocation.Inputs.Count - 1; i >= 0; i--)
            if (invocation.Inputs[i].HasOperationIndex && invocation.Inputs[i].OperationIndex >= count) invocation.Inputs.RemoveAt(i);
    }

    /// Cuts between a before and after pair, never inside one.
    static void KeepInputs(ToolInvocation invocation, int count) {
        if (count > 0 && count < invocation.Inputs.Count && invocation.Inputs[count].Role == ToolTerms.Input.After
         && invocation.Inputs[count - 1].Role == ToolTerms.Input.Before) count--;

        while (invocation.Inputs.Count > count) invocation.Inputs.RemoveAt(invocation.Inputs.Count - 1);
    }
}
