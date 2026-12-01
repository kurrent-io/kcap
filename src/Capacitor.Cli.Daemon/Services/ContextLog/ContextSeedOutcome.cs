namespace Capacitor.Cli.Daemon.Services.ContextLog;

/// <summary>What seeding a launch's history came to. A refusal is a result, never an exception.</summary>
internal abstract record ContextSeedOutcome {
    ContextSeedOutcome() { }

    /// <summary>The seed was not applied; the launch path fails the launch with
    /// <c>"context_seed_unavailable: {Detail}"</c>, and the server relaunches with the brief tier.</summary>
    public sealed record Unavailable(string Detail) : ContextSeedOutcome;
}
