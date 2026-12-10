using Capacitor.Cli.Core.Setup.Intelligence;

namespace Capacitor.Cli.Commands;

/// <summary>Where moving background intelligence off Cohere left search.</summary>
abstract record CohereSearchResetOutcome {
    CohereSearchResetOutcome() { }

    public sealed record Builtin : CohereSearchResetOutcome;

    /// <summary>This version offers no built-in model, so search works by keyword.</summary>
    public sealed record Keyword : CohereSearchResetOutcome;

    /// <param name="Message">The detail, for the terminal and the JSON line only.</param>
    public sealed record Failed(SearchResetFailure Kind, string Message) : CohereSearchResetOutcome;
}
