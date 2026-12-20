namespace Capacitor.Models.Transcripts.Harness.Codex;

/// One call, as far as its records have come. Its request, its output and a record of how it ended come in any order, and
/// any of them may never come.
public sealed class CodexCall {
    /// The event that records the call; null when only its output was seen.
    public Guid? EventId { get; init; }

    /// The name that event gives it, with any namespace.
    public string? Tool { get; init; }

    /// The item Codex writes for a call of this tool; null for a tool that can have any. Of a call that only its output is
    /// seen of it is the one that ended it.
    public string? ItemType { get; set; }

    /// The turn its record names, or the one the source was in; from a later record of it when neither was known then.
    public string? Turn { get; set; }

    /// An output written before any request with its id, in the same turn. It may be this call's, or that of one never
    /// recorded: only an output of the call's own can tell.
    public CodexAnswered? Early { get; set; }

    /// What was recorded of its ending, until it has a result to say it.
    public CodexEvidence? Ended { get; set; }

    public CodexAnswered? Result { get; set; }

    /// Its place among the whole calls of its id, in the order they became whole; null until it is.
    public int? Place { get; set; }

    internal bool IsAsked => EventId is not null;

    internal bool IsOpen => IsAsked && Result is null;

    /// Both its request and its output have come.
    internal bool IsWhole => IsAsked && Result is not null;

    /// Whether a record of <paramref name="itemType"/> can be about the call.
    internal bool Covers(string itemType) =>
        ItemType is null || ItemType == itemType
     // Codex makes the change itself when a command is a patch, and what patched may turn out to be a command.
     || ItemType == CodexItem.Command && itemType == CodexItem.Files
     || !IsAsked && ItemType == CodexItem.Files && itemType == CodexItem.Command;

    /// Whether <paramref name="earlier"/>, an output with no request, can be the output of this one.
    internal bool MayHave(CodexCall earlier) => !earlier.IsAsked && earlier.Turn == Turn && (earlier.ItemType is not { } endedAs || Covers(endedAs));

    internal void Answer(CodexAnswered result) => (Result, Early, Ended) = (result, null, null);
}
