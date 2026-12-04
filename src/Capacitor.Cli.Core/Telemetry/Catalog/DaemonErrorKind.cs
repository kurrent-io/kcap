namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>The state the setup wizard left an unsatisfied daemon in.</summary>
public enum DaemonErrorKind {
    CliMissing, RequiresSignIn, NoServerConfigured, BinaryUnresolved, StatusUnknown, TransactionActive, IdentityMismatch,
    OrphanLabel, StaleMarker, RunningUnconfirmed, Stopped, NotInstalled, Other,
}

public static class DaemonErrorKinds {
    public static string Wire(this DaemonErrorKind kind) => kind switch {
        DaemonErrorKind.CliMissing         => "cli_missing",
        DaemonErrorKind.RequiresSignIn     => "requires_sign_in",
        DaemonErrorKind.NoServerConfigured => "no_server_configured",
        DaemonErrorKind.BinaryUnresolved   => "binary_unresolved",
        DaemonErrorKind.StatusUnknown      => "status_unknown",
        DaemonErrorKind.TransactionActive  => "transaction_active",
        DaemonErrorKind.IdentityMismatch   => "identity_mismatch",
        DaemonErrorKind.OrphanLabel        => "orphan_label",
        DaemonErrorKind.StaleMarker        => "stale_marker",
        DaemonErrorKind.RunningUnconfirmed => "running_unconfirmed",
        DaemonErrorKind.Stopped            => "stopped",
        DaemonErrorKind.NotInstalled       => "not_installed",
        _                                  => "other",
    };
}
