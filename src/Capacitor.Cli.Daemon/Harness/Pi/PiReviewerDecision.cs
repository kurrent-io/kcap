namespace Capacitor.Cli.Daemon.Harness.Pi;

internal enum PiReviewerDecision {
    Allowed,
    Disabled,
    VersionUnresolved,
    BelowVerifiedFloor,
    VersionNoMinimum,
    VersionBelowMinimum,
    VersionIncomparable
}
