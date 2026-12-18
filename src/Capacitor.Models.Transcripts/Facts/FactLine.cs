namespace Capacitor.Models.Transcripts.Facts;

/// A source line as its recorder received it.
public readonly record struct FactLine(string Text, int Number, DateTimeOffset ReceivedAt);
