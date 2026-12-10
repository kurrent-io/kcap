namespace Capacitor.Cli.Commands;

/// <summary>Where moving background intelligence off Cohere left search.</summary>
abstract record CohereSearchResetOutcome {
    CohereSearchResetOutcome() { }

    public sealed record Builtin : CohereSearchResetOutcome;

    /// <summary>This version offers no built-in model, so search works by keyword.</summary>
    public sealed record Keyword : CohereSearchResetOutcome;

    /// <summary>Search still points at Cohere.</summary>
    public sealed record Failed(string Message) : CohereSearchResetOutcome;
}
