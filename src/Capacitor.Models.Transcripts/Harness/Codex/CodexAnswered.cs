namespace Capacitor.Models.Transcripts.Harness.Codex;

/// A result already returned, kept for a record that says more about it.
/// <param name="Refused">It said the call was denied or cancelled, which a failure reported later does not replace.</param>
/// <param name="Call">Null when no call with its id had been seen.</param>
/// <param name="Header">What its header reads as if its call turns out to be a tool that writes one.</param>
/// <param name="Turn">The turn that a record of how it ended gave it, when no call had been seen.</param>
public sealed record CodexAnswered(Guid EventId, bool Refused, CodexCallScope? Call, CodexHeader? Header = null, string? Turn = null) {
    internal CodexCallScope? Scope => Call ?? (Turn is null ? null : new(null, Turn));

    /// Whether it came before any call with its id, and nothing says that a call made in <paramref name="turn"/> is another.
    internal bool CanAnswer(string? turn) => Call is null && (Turn is null || turn is null || Turn == turn);
}
