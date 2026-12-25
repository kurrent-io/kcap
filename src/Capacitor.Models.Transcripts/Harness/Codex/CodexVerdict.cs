using Capacitor.Models.Transcripts.Tools;
using Kurrent.Agent.Schema.Events;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// How a call ended, as far as its records say.
/// <param name="Outcome">A <see cref="ToolTerms.Outcome"/>.</param>
/// <param name="ExitCode">Null when none of them has one.</param>
public readonly record struct CodexVerdict(string Outcome, int? ExitCode) {
    internal static CodexVerdict Of(string outcome, ToolResultDetails? details) => new(outcome, details is { HasExitCode: true } ? details.ExitCode : null);

    /// What this comes to with another record of the same call, whichever is read first. A refusal stands, and next to it an
    /// exit code. Between two that say as much a failure stands: that the call completed, or changed a file, does not say that
    /// it worked.
    internal CodexVerdict With(CodexVerdict other) =>
        new(other.Rank > Rank ? other.Outcome : Outcome, other.CodeRank.CompareTo(CodeRank) > 0 ? other.ExitCode : ExitCode);

    int Rank => Outcome switch {
        ToolTerms.Outcome.Denied    => 6,
        ToolTerms.Outcome.Cancelled => 5,
        ToolTerms.Outcome.Failed    => ExitCode is null ? 2 : 4,
        ToolTerms.Outcome.Succeeded => ExitCode is null ? 1 : 3,
        _                           => 0,
    };

    /// Two codes that both fail differ in nothing that matters; the higher one stands, so that the order does not.
    (int, int) CodeRank => ExitCode switch { null => (0, 0), 0 => (1, 0), { } code => (2, code) };
}
