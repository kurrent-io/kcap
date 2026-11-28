namespace Capacitor.Cli.Daemon.Harness.Antigravity;

/// <summary>
/// <c>AGY_ADC_AUTH</c>, which puts agy on Google Cloud credentials instead of its own sign-in, reaches agy
/// turns and nothing else the daemon starts. Under it agy fires no hooks, so an agent or shell that
/// inherited it would run the user's own agy uncaptured, and on credentials the user may have retired.
/// </summary>
internal static class AntigravityAdcFlag {
    internal const string Variable = "AGY_ADC_AUTH";

    /// <summary>Moves the flag from the daemon's own environment into <paramref name="config"/>. Must run
    /// before anything spawns, since every child's environment is built from the daemon's.</summary>
    internal static void Capture(DaemonConfig config, Func<string, string?> get, Action<string> clear) {
        config.AntigravityAdcAuth = get(Variable);
        clear(Variable);
    }

    /// <summary>Gives a turn exactly the captured flag, removing an inherited one when nothing was captured.</summary>
    internal static void Apply(IDictionary<string, string?> env, string? captured) {
        if (captured is null) env.Remove(Variable);
        else                  env[Variable] = captured;
    }
}
