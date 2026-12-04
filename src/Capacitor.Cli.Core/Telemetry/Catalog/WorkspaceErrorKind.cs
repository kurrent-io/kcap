namespace Capacitor.Cli.Core.Telemetry.Catalog;

public enum WorkspaceErrorKind {
    InvalidName, NameTaken, NameReserved, InviteRequired, InvalidCode, CodeExhausted, FreeUnavailable, Forbidden,
    Unreachable, Timeout, ServerError, Other,
}

public static class WorkspaceErrors {
    /// <summary>The closed kind of a provisioning failure reason; a reason the server words is <c>other</c> unless listed.</summary>
    public static WorkspaceErrorKind From(string reason) => reason switch {
        "invalid" or "blocked"                                 => WorkspaceErrorKind.InvalidName,
        "taken" or "unavailable" or "conflict"                 => WorkspaceErrorKind.NameTaken,
        "reserved"                                             => WorkspaceErrorKind.NameReserved,
        "invite_required"                                      => WorkspaceErrorKind.InviteRequired,
        "invalid_code"                                         => WorkspaceErrorKind.InvalidCode,
        "code_exhausted"                                       => WorkspaceErrorKind.CodeExhausted,
        "free_unavailable"                                     => WorkspaceErrorKind.FreeUnavailable,
        "forbidden"                                            => WorkspaceErrorKind.Forbidden,
        "unreachable" or "availability_unreachable"            => WorkspaceErrorKind.Unreachable,
        "poll_timeout"                                         => WorkspaceErrorKind.Timeout,
        "http_5xx" or "active_no_org" or "provisioning_failed" => WorkspaceErrorKind.ServerError,
        _                                                      => WorkspaceErrorKind.Other,
    };

    public static string Wire(this WorkspaceErrorKind kind) => kind switch {
        WorkspaceErrorKind.InvalidName     => "invalid_name",
        WorkspaceErrorKind.NameTaken       => "name_taken",
        WorkspaceErrorKind.NameReserved    => "name_reserved",
        WorkspaceErrorKind.InviteRequired  => "invite_required",
        WorkspaceErrorKind.InvalidCode     => "invalid_code",
        WorkspaceErrorKind.CodeExhausted   => "code_exhausted",
        WorkspaceErrorKind.FreeUnavailable => "free_unavailable",
        WorkspaceErrorKind.Forbidden       => "forbidden",
        WorkspaceErrorKind.Unreachable     => "unreachable",
        WorkspaceErrorKind.Timeout         => "timeout",
        WorkspaceErrorKind.ServerError     => "server_error",
        _                                  => "other",
    };
}
