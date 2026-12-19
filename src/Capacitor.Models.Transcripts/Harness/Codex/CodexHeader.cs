using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// What the lines above an output and the status beside it say, whichever tool wrote it. Only the tool tells what they
/// mean, and whether the lines are a header or the output's own text.
/// <param name="Script">How a script ended, as a <see cref="Tools.ToolTerms.Outcome"/>.</param>
/// <param name="Ended">Another record has said how the call ended, so only the exit code is left to say.</param>
public sealed record CodexHeader(int? ExitCode, string? Script, DateTimeOffset At, string? RecordTimestamp, string? Status = null, bool Ended = false) {
    /// What this still says beside <paramref name="ending"/>, whichever of the two is read first.
    internal CodexHeader Beside(ToolResultAmended ending) => this with {
        ExitCode = ending.Details?.HasExitCode == true ? null : ExitCode,
        Ended    = Ended || ending is { HasOutcome: true, Outcome: not Tools.ToolTerms.Outcome.Unknown },
    };
}
