namespace Capacitor.Cli.Core.Telemetry.Catalog;

/// <summary>Why a local install failed: the installer's own failure code, or what the app saw when it gave none.</summary>
public enum LocalInstallErrorKind {
    UnsupportedPlatform, MuslUnsupported, SocketPathTooLong, UnsafeRoot, RegistryUnreadable, ConfigUnreadable, OtherServer,
    LeftoverState, AnswerRequired, InvalidArguments, LifecycleBusy, BundleNotPublished, DownloadFailed, VerificationFailed,
    StartFailed, NotOurServer, CommitFailed, RecoveryFailed, Cancelled, ClientBelowFloor, ServerMissing, ServiceMissing,
    RecoveryRestartFailed, CliMissing, SpawnFailed, NoFailureLine, Other,
}

public static class LocalInstallErrors {
    public static LocalInstallErrorKind From(string code) {
        foreach (var kind in Enum.GetValues<LocalInstallErrorKind>())
            if (kind.Wire() == code) return kind;

        return LocalInstallErrorKind.Other;
    }

    public static string Wire(this LocalInstallErrorKind kind) => kind switch {
        LocalInstallErrorKind.UnsupportedPlatform   => "unsupported_platform",
        LocalInstallErrorKind.MuslUnsupported       => "musl_unsupported",
        LocalInstallErrorKind.SocketPathTooLong     => "socket_path_too_long",
        LocalInstallErrorKind.UnsafeRoot            => "unsafe_root",
        LocalInstallErrorKind.RegistryUnreadable    => "registry_unreadable",
        LocalInstallErrorKind.ConfigUnreadable      => "config_unreadable",
        LocalInstallErrorKind.OtherServer           => "other_server",
        LocalInstallErrorKind.LeftoverState         => "leftover_state",
        LocalInstallErrorKind.AnswerRequired        => "answer_required",
        LocalInstallErrorKind.InvalidArguments      => "invalid_arguments",
        LocalInstallErrorKind.LifecycleBusy         => "lifecycle_busy",
        LocalInstallErrorKind.BundleNotPublished    => "bundle_not_published",
        LocalInstallErrorKind.DownloadFailed        => "download_failed",
        LocalInstallErrorKind.VerificationFailed    => "verification_failed",
        LocalInstallErrorKind.StartFailed           => "start_failed",
        LocalInstallErrorKind.NotOurServer          => "not_our_server",
        LocalInstallErrorKind.CommitFailed          => "commit_failed",
        LocalInstallErrorKind.RecoveryFailed        => "recovery_failed",
        LocalInstallErrorKind.Cancelled             => "cancelled",
        LocalInstallErrorKind.ClientBelowFloor      => "client_below_floor",
        LocalInstallErrorKind.ServerMissing         => "server_missing",
        LocalInstallErrorKind.ServiceMissing        => "service_missing",
        LocalInstallErrorKind.RecoveryRestartFailed => "recovery_restart_failed",
        LocalInstallErrorKind.CliMissing            => "cli_missing",
        LocalInstallErrorKind.SpawnFailed           => "spawn_failed",
        LocalInstallErrorKind.NoFailureLine         => "no_failure_line",
        _                                           => "other",
    };
}
