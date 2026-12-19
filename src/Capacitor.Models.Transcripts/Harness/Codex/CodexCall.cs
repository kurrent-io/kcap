namespace Capacitor.Models.Transcripts.Harness.Codex;

/// One call, as far as its records have come. Its request, its output and a record of how it ended come in any order, and
/// any of them may never come.
public sealed class CodexCall {
    /// The name its event gives it, with any namespace; null when its request was not seen.
    public string? Tool { get; init; }

    /// The item Codex writes for a call of this tool; null for a tool that can have any. Of a call whose request was not
    /// seen it is the one that ended it.
    public string? ItemType { get; set; }

    /// The turn its record names, or the one the source was in; null when neither is known.
    public string? Turn { get; init; }

    /// Whether its events name the turn. The request and the result always agree on that.
    public bool NamesTurn { get; set; }

    /// An output written before any request with its id, in the same turn. It may be this call's, or that of one never
    /// recorded: only an output of the call's own can tell.
    public CodexAnswered? Early { get; set; }

    /// What was recorded of its ending, until it has a result to say it.
    public CodexEvidence? Ended { get; set; }

    public CodexAnswered? Result { get; set; }

    internal bool IsAsked => Tool is not null;

    internal bool IsOpen => IsAsked && Result is null;

    /// The turn as its events give it: empty when they have to name it and it is not known.
    internal string? NamedTurn => NamesTurn ? Turn ?? "" : null;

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
