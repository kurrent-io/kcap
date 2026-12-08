namespace Capacitor.Cli.Commands;

/// <summary>
/// Thrown by <see cref="SessionImporter.SendTranscriptBatches"/> once it has sent the lines before one whose redaction ran
/// out of time. The line is held, never marked: the server would keep a marker under its number, and a later replay that
/// redacts it in time would project an event the server never stored.
/// </summary>
internal sealed class CaptureLineHeldException() : Exception("A line could not be redacted in time; the import stopped before it.");
