namespace Capacitor.Models.Transcripts.ContextLog;

/// A daemon's coded launch failure reason is "{code}: {detail}".
public static class ContextLaunchFailureCodes {
    /// A native seed was not applied; the server relaunches with the brief tier.
    public const string SeedUnavailable = "context_seed_unavailable";

    public static bool Is(string? reason, string code) =>
        reason is not null && reason.StartsWith(code + ":", StringComparison.Ordinal);
}
