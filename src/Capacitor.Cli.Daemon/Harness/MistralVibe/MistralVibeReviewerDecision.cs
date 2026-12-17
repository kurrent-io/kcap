namespace Capacitor.Cli.Daemon.Harness.MistralVibe;

internal enum MistralVibeReviewerDecision {
    Allowed,
    Disabled,
    VersionUnresolved,
    VersionNoMinimum,
    VersionBelowMinimum,
    VersionIncomparable
}
