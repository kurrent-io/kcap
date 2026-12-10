namespace Capacitor.Cli.Core.Setup.Intelligence;

public abstract record IntelligenceSetupOutcome {
    IntelligenceSetupOutcome() { }

    /// <param name="SearchNotReset">Why search by meaning, which embedded through Cohere, could not be moved off it when
    /// the answer left Cohere; it then works by keyword only. Null when search needed no change or was moved.</param>
    public sealed record Applied(IntelligenceSetupResponse Response, string? SearchNotReset = null) : IntelligenceSetupOutcome;

    /// <summary>The server refused the answer and stored nothing; <paramref name="Error"/> is its code.</summary>
    public sealed record Refused(string Error) : IntelligenceSetupOutcome;

    /// <summary>The answer may not have reached the server.</summary>
    public sealed record Failed(string Problem) : IntelligenceSetupOutcome;
}
