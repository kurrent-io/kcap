namespace Capacitor.Models.Transcripts.Harness.Codex;

/// A result already returned, kept for a record that says more about it. <paramref name="Refused"/> is set when it said
/// the call was denied or cancelled, which a failure reported later does not replace.
public sealed record CodexAnswered(Guid EventId, bool Refused);
