namespace Capacitor.Models.Transcripts.Harness.Codex;

/// A result already returned, kept for a record that says more about it.
/// <param name="Verdict">How it says the call ended, as corrected since.</param>
/// <param name="Header">What its header reads as if its call turns out to be a tool that writes one.</param>
public sealed record CodexAnswered(Guid EventId, CodexVerdict Verdict, CodexHeader? Header = null);
