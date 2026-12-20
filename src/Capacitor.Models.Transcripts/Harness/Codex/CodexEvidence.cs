using Capacitor.Models.Transcripts.Facts;
using Capacitor.Models.Transcripts.Replay;
using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// How a call ended, from a record other than its output. Held until the output comes, so that the two make one result.
/// <paramref name="Json"/> is a `ToolResultAmended` without its target, <paramref name="HasOutput"/> set when the record
/// carried output this leaves out.
/// <param name="ItemType">The item it ended.</param>
/// <param name="Turn">The turn it names; null when it names none.</param>
public sealed record CodexEvidence(Guid RecordId, DateTimeOffset At, string? RecordTimestamp, string Json, bool HasOutput, string ItemType, string? Turn) {
    /// The turn the source was in when one that names none was held. It keeps it apart from endings of other turns, and
    /// says nothing of which call it is of.
    public string? HeldIn { get; init; }

    internal static CodexEvidence Of(CodexRecord record, ToolResultAmended evidence, bool hasOutput, string itemType, string? turn) =>
        new(record.Id, record.At, record.Timestamp, evidence.ToString(), hasOutput, itemType, turn);

    internal ToolResultAmended Read() => ToolResultAmended.Parser.ParseJson(Json);

    internal CodexRecord Record => new(RecordId, At, RecordTimestamp);

    /// Completes a result whose own text says less.
    internal void Complete(ToolResultReceived result) {
        var evidence = Read();
        (result.Outcome, result.Details) = Join((result.Outcome, result.Details), evidence);
        ToolResultCorrection.Merge(result.Extensions, evidence.Extensions);
    }

    /// Another record of the same ending, added by the rule a reader adds it by when the output has come already.
    internal CodexEvidence With(CodexEvidence later) {
        var evidence = Read();
        var more     = later.Read();
        (evidence.Outcome, evidence.Details) = Join((evidence.Outcome, evidence.Details), more);
        ToolResultCorrection.Merge(evidence.Extensions, more.Extensions);
        return this with {
            Json      = evidence.ToString(),
            HasOutput = HasOutput || later.HasOutput,
            ItemType  = KindOf(ItemType, later.ItemType),
            Turn      = Turn ?? later.Turn,
        };
    }

    /// A command that is a patch ends as both, and no tool that only patches does.
    internal static string KindOf(string? first, string second) => first == CodexItem.Command ? first : second;

    /// The result of a call whose output never came, or that has none: an item Codex ran inside a script.
    /// <param name="call">What it says of its call, as <see cref="PairEvidence.Call"/>.</param>
    internal CanonicalEvent Result(string callId, string? call) {
        var result = new ToolResultReceived { CallId = callId, Outcome = ToolTerms.Outcome.Unknown, Origin = ToolTerms.Origin.Reported };
        Complete(result);
        PairEvidence.Name(result.Extensions, PairEvidence.Call, call);
        if (HasOutput) (result.Details ??= new()).OutputTruncated = true;
        return FactEvents.Result(result, TranscriptIds.CodexCompletion(RecordId), At, RecordTimestamp);
    }

    static (string, ToolResultDetails?) Join((string Outcome, ToolResultDetails? Details) known, ToolResultAmended more) {
        var verdict = CodexVerdict.Of(known.Outcome, known.Details).With(CodexVerdict.Of(more.Outcome, more.Details));
        var details = more.Details is { } added ? ToolResultCorrection.Merge(known.Details, added) : known.Details;
        if (verdict.ExitCode is { } exit) details!.ExitCode = exit;
        if (details is not null) ToolBudget.Fit(details);
        return (verdict.Outcome, details);
    }
}
