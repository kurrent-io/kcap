using Capacitor.Models.Transcripts.Tools;

namespace Capacitor.Models.Transcripts.Harness.Codex;

/// How a call ended, as far as its records say.
/// <param name="Outcome">A <see cref="ToolTerms.Outcome"/>.</param>
/// <param name="HasExitCode">An exit code says it.</param>
public readonly record struct CodexVerdict(string Outcome, bool HasExitCode) {
    /// What this comes to with another record of the same call, whichever is read first. A refusal stands, and next to it an
    /// exit code. Without one a failure stands: that the call completed, or changed a file, does not say that it worked.
    internal CodexVerdict With(CodexVerdict other) =>
        IsRefusal || other.Outcome == ToolTerms.Outcome.Unknown ? this
        : other.IsRefusal || other.HasExitCode ? other
        : HasExitCode || Outcome == ToolTerms.Outcome.Failed ? this
        : other;

    bool IsRefusal => Outcome is ToolTerms.Outcome.Denied or ToolTerms.Outcome.Cancelled;
}
