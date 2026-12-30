using System.Globalization;
using Capacitor.Models.Transcripts.Replay;
using Capacitor.Models.Transcripts.Tools;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.ToolViews;

/// The detail of an opened row. Requests, confirmed changes and decisions each have a section of their own, so none can
/// be taken for another.
static class ToolSections {
    public static IReadOnlyList<ToolSection> Of(ToolUse use, ToolViewLimits limits) {
        var all = new (ToolSectionKind Kind, List<ToolPreview> Previews)[] {
            (ToolSectionKind.Request, use.Call is { } call ? Request(call) : []),
            (ToolSectionKind.Operations, use.Call is { } asked ? [.. asked.Operations.Select(Operation)] : []),
            (ToolSectionKind.Decisions, [.. use.Interrupts.SelectMany(i => Decision(i, use.Call))]),
            (ToolSectionKind.Progress, use is { Progress: { } progress, State: not ToolUseState.Answered } ? [new(null, progress.Content)] : []),
            (ToolSectionKind.Output, use.Result is { Body.Length: > 0 } result ? [new(null, result.Body)] : []),
            (ToolSectionKind.Changes, Changes(use.Result?.Details?.AppliedChanges)),
            (ToolSectionKind.Facts, Facts(use)),
        };
        return [.. all.Where(s => s.Previews.Count > 0).Select(s => Cut(s.Kind, s.Previews, limits))];
    }

    static ToolSection Cut(ToolSectionKind kind, List<ToolPreview> previews, ToolViewLimits limits) {
        var count = Math.Min(previews.Count, limits.Previews);
        // Never half of a before and after pair.
        if (count > 0 && count < previews.Count && previews[count - 1].Label == ToolTerms.Input.Before) count--;

        return new(kind, [.. previews.Take(count).Select(p => Cut(p, limits.PreviewLength))], previews.Count - count);
    }

    static ToolPreview Cut(ToolPreview preview, int length) {
        if (preview.Text.Length <= length) return preview;

        var end = length > 0 && char.IsHighSurrogate(preview.Text[length - 1]) ? length - 1 : length;
        return preview with { Text = preview.Text[..end], IsCut = true };
    }

    /// The text the request's references name. Without any, or with one that names nothing, the arguments as recorded.
    static List<ToolPreview> Request(ToolCallInfo call) {
        if (call.Invocation is { Inputs.Count: > 0 } invocation) {
            var named = invocation.Inputs.Select(i => (i.Role, Text: ToolInputPointer.Text(call.Arguments, i.ArgumentPointer, i.Role))).ToList();
            if (named.All(n => n.Text is not null)) return [.. named.Select(n => new ToolPreview(n.Role, Words(n.Text!)))];
        }

        return call.Arguments is { Fields.Count: > 0 } arguments ? [new(null, Json(arguments))] : [];
    }

    /// An argument vector keeps its boundaries: an item that a space or a quote would hide is quoted.
    static string Words(IReadOnlyList<string> text) =>
        text is [var one] ? one : string.Join(' ', text.Select(t => t.Length > 0 && !t.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'') ? t : $"'{t.Replace("'", "'\\''")}'"));

    static ToolPreview Operation(ToolOperation operation) => new(operation.ToolKind, operation.TargetCase switch {
        ToolOperation.TargetOneofCase.FileRead   => operation.FileRead.Path + Range(operation.FileRead),
        ToolOperation.TargetOneofCase.FileChange => Change(operation.FileChange),
        ToolOperation.TargetOneofCase.UserQuestion => "question",
        _ => string.Join(" in ", ToolTargets.Labels(operation).Where(l => l.Length > 0)),
    });

    static string Range(ToolFileRead read) => read switch {
        { HasFirstLine: true, HasLimit: true } => $":{Number(read.FirstLine)}-{Number((long)read.FirstLine + read.Limit - 1)}",
        { HasFirstLine: true }                 => $":{Number(read.FirstLine)}",
        { HasLimit: true }                     => $":1-{Number(read.Limit)}",
        _                                      => "",
    };

    static string Change(ToolFileChange change) => change.HasTo ? $"{change.Op} {change.Path} → {change.To}" : $"{change.Op} {change.Path}";

    /// A change list that is there and empty says that nothing changed; one that is not there says nothing.
    static List<ToolPreview> Changes(ToolFileChanges? changes) =>
        changes is null ? [] : changes.Items.Count == 0 ? [new(null, "No files changed")] : [.. changes.Items.Select(c => new ToolPreview(c.Op, Change(c)))];

    static IEnumerable<ToolPreview> Decision(ToolInterrupt interrupt, ToolCallInfo? call) {
        var issued = interrupt.Issued;
        if (issued.Prompt.Length > 0) yield return new(issued.Kind, issued.Prompt);
        // What was approved is what was asked, which need not be what the call recorded.
        if (issued.ProposedArguments is { } proposed && !proposed.Equals(call?.Arguments)) yield return new("proposed", Json(proposed));
        foreach (var question in issued.Questions) yield return new("question", question.Prompt);

        if (interrupt.Resolved is not { } resolved) {
            yield return new("decision", "No decision recorded");
            yield break;
        }

        yield return new("decision", resolved.Outcome);
        if (resolved.UpdatedArguments is { } updated) yield return new("changed to", Json(updated));
        foreach (var answer in resolved.Answers) yield return new("answer", Answer(issued, answer));
    }

    static string Answer(InterruptIssued issued, InterruptAnswer answer) {
        var options = issued.Questions.FirstOrDefault(q => q.Id == answer.QuestionId)?.Options;
        var chosen  = answer.OptionIds.Select(id => options?.FirstOrDefault(o => o.Id == id)?.Label is { Length: > 0 } label ? label : id);
        return string.Join(", ", chosen.Append(answer.Text).Where(t => t.Length > 0));
    }

    static List<ToolPreview> Facts(ToolUse use) {
        var facts = new List<ToolPreview>();
        if (use.Endpoint is { } endpoint) {
            facts.Add(new("endpoint", ToolPhrases.Name(endpoint.Endpoint)));
            if (endpoint.Disputed is { } other) facts.Add(new("reported endpoint", ToolPhrases.Name(other)));
        }

        if (use.Result is not { } result) return facts;

        if (result.Origin == ToolTerms.Origin.Synthetic) facts.Add(new("origin", "Not reported by the tool"));
        if (result.Details is not { } details) return facts;

        if (details.HasExitCode) facts.Add(new("exit code", Number(details.ExitCode)));
        if (details.HasDurationMs) facts.Add(new("duration", $"{Number(details.DurationMs)} ms"));
        if (details.HasLines) facts.Add(new("lines", Number(details.Lines)));
        if (details.HasMatches) facts.Add(new("matches", Number(details.Matches)));
        if (details.OutputTruncated) facts.Add(new("output", "Truncated by the tool"));
        if (details.McpResult is { HasErrorKind: true } mcp) facts.Add(new("error", mcp.ErrorKind));
        return facts;
    }

    static string Json(Struct arguments) => JsonFormatter.Default.Format(arguments);

    static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
}
