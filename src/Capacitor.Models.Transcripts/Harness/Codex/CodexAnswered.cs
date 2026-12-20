namespace Capacitor.Models.Transcripts.Harness.Codex;

/// A result already returned, kept for a record that says more about it.
/// <param name="Call">What it says of its call, as <see cref="Replay.PairEvidence.Call"/>; null when it says nothing.</param>
/// <param name="Refused">It said the call was denied or cancelled, which a failure reported later does not replace.</param>
/// <param name="Header">What its header reads as if its call turns out to be a tool that writes one.</param>
public sealed record CodexAnswered(Guid EventId, string? Call, bool Refused, CodexHeader? Header = null);
