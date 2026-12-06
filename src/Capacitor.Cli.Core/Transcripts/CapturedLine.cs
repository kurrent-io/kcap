namespace Capacitor.Cli.Core.Transcripts;

/// <summary>What a producer's capture made of a raw line. A kept line carries the text the producer sent, redacted:
/// that text, not the raw line, is what the server stored and what an id hashed from the line's bytes hashes.</summary>
public readonly record struct CapturedLine(LineCapture Capture, string? Line) {
    public static CapturedLine Kept(string line) => new(LineCapture.Kept, line);

    public static readonly CapturedLine Lost      = new(LineCapture.Lost, null);
    public static readonly CapturedLine Undecided = new(LineCapture.Undecided, null);
}
