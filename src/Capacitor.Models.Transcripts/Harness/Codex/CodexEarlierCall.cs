namespace Capacitor.Models.Transcripts.Harness.Codex;

/// A call whose id has been used again since. A record of how it ended still names its turn.
/// <param name="Result">Null when it got none.</param>
public sealed record CodexEarlierCall(CodexCallScope Scope, CodexAnswered? Result);
