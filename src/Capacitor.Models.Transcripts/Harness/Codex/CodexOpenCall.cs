namespace Capacitor.Models.Transcripts.Harness.Codex;

/// A call still without a result.
/// <param name="Early">An output written before any call with its id. It may be this call's, or that of one never
/// recorded: only an output of the call's own can tell.</param>
public sealed record CodexOpenCall(string Tool, CodexCallScope Scope, CodexAnswered? Early);
