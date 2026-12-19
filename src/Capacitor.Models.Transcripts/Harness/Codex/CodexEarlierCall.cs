namespace Capacitor.Models.Transcripts.Harness.Codex;

/// A call, or an output whose call was not seen, whose id stands for another call now. What is still written about it names
/// its turn.
/// <param name="Result">Null while it has none.</param>
public sealed record CodexEarlierCall(CodexCallScope Scope, CodexAnswered? Result);
