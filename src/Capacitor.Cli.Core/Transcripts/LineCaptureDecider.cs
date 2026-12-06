namespace Capacitor.Cli.Core.Transcripts;

/// <summary>Captures a line for a replay as the producer that sends the lines after it did, by running that producer's
/// redaction: kept with the text it sent, or lost, or still undecided when that redaction runs out of time or
/// <paramref name="ct"/> ends the replay first.</summary>
public delegate CapturedLine LineCaptureDecider(string rawLine, CancellationToken ct);
