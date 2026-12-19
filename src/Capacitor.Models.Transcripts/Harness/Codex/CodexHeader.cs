namespace Capacitor.Models.Transcripts.Harness.Codex;

/// What the lines above an output and the status beside it say, whichever tool wrote it. Only the tool tells what they
/// mean, and whether the lines are a header or the output's own text.
/// <param name="Script">How a script ended, as a <see cref="Tools.ToolTerms.Outcome"/>.</param>
public sealed record CodexHeader(int? ExitCode, string? Script, DateTimeOffset At, string? RecordTimestamp, string? Status = null);
