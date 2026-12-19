namespace Capacitor.Models.Transcripts.Harness.Codex;

/// A call still without a result.
/// <param name="Early">An output written before any call with its id, in the same turn. It may be this call's, or that of
/// one never recorded: only an output of the call's own can tell.</param>
/// <param name="Ended">What was recorded of its ending so far. It goes where the call goes, so a call that can still get
/// its output keeps it.</param>
public sealed record CodexOpenCall(CodexCallScope Scope, CodexAnswered? Early, CodexEvidence? Ended = null);
