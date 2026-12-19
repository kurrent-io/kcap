using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Replay;
using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// How a call ended, from a record other than its output. Held until the output comes, so that the two make one result.
/// <paramref name="Json"/> is a `ToolResultAmended` without its target, <paramref name="HasOutput"/> set when the record
/// carried output this leaves out, <paramref name="Turn"/> only while no call with its id has been seen.
public sealed record CodexEvidence(Guid RecordId, DateTimeOffset At, string? RecordTimestamp, string Json, bool HasOutput, string? Turn = null) {
    internal static CodexEvidence Of(CodexRecord record, ToolResultAmended evidence, bool hasOutput) =>
        new(record.Id, record.At, record.Timestamp, evidence.ToString(), hasOutput);

    /// The same evidence with the turn it names, for a result whose call has not been seen: a reader that has only the
    /// events would otherwise give the result to the next call with its id.
    internal CodexEvidence InTurn(string? turn) {
        if (turn is null) return this;

        var evidence = Read();
        CodexExtension.Merge(evidence.Extensions, CodexExtension.InTurn(turn));
        return this with { Json = evidence.ToString(), Turn = turn };
    }

    internal ToolResultAmended Read() => ToolResultAmended.Parser.ParseJson(Json);

    /// Completes a result whose own text says less. A refusal the text states outright is the stronger statement.
    internal void Complete(ToolResultReceived result) {
        var evidence = Read();
        if (evidence.Outcome != ToolTerms.Outcome.Unknown && !IsRefusal(result.Outcome)) result.Outcome = evidence.Outcome;
        if (evidence.Details is { } details) result.Details = ToolResultCorrection.Merge(result.Details, details);
        foreach (var (slug, block) in evidence.Extensions) result.Extensions[slug] = block;
    }

    /// Another record of the same ending, added by the rule a reader adds it by when the output has come already.
    internal CodexEvidence With(CodexEvidence later) {
        var evidence = Read();
        var more     = later.Read();
        if (more.Outcome != ToolTerms.Outcome.Unknown && !IsRefusal(evidence.Outcome)) evidence.Outcome = more.Outcome;
        if (more.Details is { } details) evidence.Details = ToolResultCorrection.Merge(evidence.Details, details);
        foreach (var (slug, block) in more.Extensions) evidence.Extensions[slug] = block;
        return this with { Json = evidence.ToString(), HasOutput = HasOutput || later.HasOutput };
    }

    /// The result of a call whose output never came, or that has none: an item Codex ran inside a script.
    internal CanonicalEvent Result(string callId) {
        var result = new ToolResultReceived { CallId = callId, Outcome = ToolTerms.Outcome.Unknown, Origin = ToolTerms.Origin.Reported };
        Complete(result);
        if (HasOutput) (result.Details ??= new()).OutputTruncated = true;
        return FactEvents.Result(result, TranscriptIds.CodexCompletion(RecordId), At, RecordTimestamp);
    }

    internal static bool IsRefusal(string outcome) => outcome is ToolTerms.Outcome.Denied or ToolTerms.Outcome.Cancelled;
}
