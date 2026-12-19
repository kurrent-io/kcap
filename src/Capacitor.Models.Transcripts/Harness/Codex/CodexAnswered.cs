namespace Capacitor.Models.Transcripts.Harness.Codex;

/// A result already returned, kept for a record that says more about it.
/// <param name="Refused">It said the call was denied or cancelled, which a failure reported later does not replace.</param>
/// <param name="Call">Null when no call with its id had been seen.</param>
/// <param name="Header">What its header reads as if its call turns out to be a tool that writes one.</param>
public sealed record CodexAnswered(Guid EventId, bool Refused, CodexCallScope? Call, CodexHeader? Header = null);
