using Capacitor.Cli.Core.ContextLog;
using Capacitor.Models.Transcripts.ContextLog;

namespace Capacitor.Cli.Daemon.Services.ContextLog;

/// <summary>Dispatches a launch's <see cref="ContextSeedReference"/> by tier.</summary>
internal static class ContextSeeding {
    /// <summary>Null when the launch needs no native seeding: no seed, <c>none</c> or <c>brief</c> (the brief rides
    /// the prompt). This daemon applies no native tier, so any other tier is unavailable and the launch must fail
    /// coded before anything is minted or spawned.</summary>
    public static ContextSeedOutcome? ForLaunch(string vendor, ContextSeedReference? seed) =>
        seed?.Tier switch {
            null or ContextSeedTiers.None or ContextSeedTiers.Brief => null,
            var tier => new ContextSeedOutcome.Unavailable($"{vendor} cannot apply a {tier} seed on this daemon"),
        };

    public static string FailureReason(ContextSeedOutcome.Unavailable unavailable) =>
        $"{ContextLaunchFailureCodes.SeedUnavailable}: {unavailable.Detail}";
}
