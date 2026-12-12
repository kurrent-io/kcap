using Capacitor.Cli.Core.Auth;
using Capacitor.Cli.Core.LocalIpc;
using Capacitor.Remote.Models;

namespace Capacitor.Client;

/// <summary>Whether an ended session can be started again where it ran: the viewer's own session (only the owner's
/// listing carries a recording), recorded on this machine under a known store, with the server and this machine's
/// daemon both able to carry it, and the daemon's probe finding the vendor, the directory and that store still usable
/// here.</summary>
public static class ResumeInPlace {
    public const string NotEnded = "not_ended";
    public const string NotRecorded = "not_recorded";
    public const string RecordedElsewhere = "recorded_elsewhere";
    public const string ServerUnsupported = "server_unsupported";
    public const string DaemonUnsupported = "daemon_unsupported";
    public const string DaemonOnAnotherServer = "daemon_on_another_server";

    /// <summary>The server or the daemon did not answer, so whether it can is not known.</summary>
    public const string Unknown = "unknown";

    /// <param name="features">Reads the server's launch features, null where it did not answer. Called only once the
    /// session's own checks pass, so a session that plainly cannot resume costs no server read.</param>
    /// <param name="daemonServerUrl">The server the daemon is signed in to, from its snapshot; null before one.</param>
    /// <param name="probe">The daemon's probe; null where it did not answer.</param>
    /// <returns>Null where it can, otherwise why not: one of these, or the probe's own refusal.</returns>
    public static async Task<string?> RefusalAsync(
            RepoSessionDto session, string? localMachineId, Func<CancellationToken, Task<IReadOnlySet<string>?>> features,
            AttachStatus? daemon, string? daemonServerUrl, string? appServerUrl,
            Func<ResumeProbeRequestDto, CancellationToken, Task<ResumeProbeReplyDto?>> probe, CancellationToken ct) {
        if (session is not { Status: "ended", Cwd: { Length: > 0 } cwd, Vendor: { Length: > 0 } vendor }) return NotEnded;
        if (session.Recording is not { MachineId: { Length: > 0 } machine, ConfigDir: { Length: > 0 } store } recording) return NotRecorded;
        if (localMachineId != machine) return RecordedElsewhere;
        if (await features(ct) is not { } served) return Unknown;
        if (!served.Contains(ResumeInPlaceWire.Capability)) return ServerUnsupported;
        if (!CanResume(daemon)) return DaemonUnsupported;
        if (daemonServerUrl is null || !ServerIdentity.SameServer(daemonServerUrl, appServerUrl)) return DaemonOnAnotherServer;

        try {
            return await probe(new ResumeProbeRequestDto(session.SessionId, vendor, cwd, recording.AccountId, store), ct) is { } reply
                ? reply.Refusal
                : Unknown;
        } catch (Exception ex) when (ex is not OperationCanceledException) {
            return Unknown;
        }
    }

    public static bool CanResume(AttachStatus? daemon) =>
        daemon is { State: AttachState.Connected } && daemon.Capabilities?.Contains(ResumeInPlaceWire.Capability) == true;

    /// <summary>The session's own vendor in its own directory on this machine's daemon, with the launcher's defaults
    /// and the prompt alone. For a session <see cref="RefusalAsync"/> passed.</summary>
    public static LaunchRequest Launch(string daemonName, RepoSessionDto session, string? prompt) {
        var vendor = session.Vendor!;
        return new LaunchRequest(
            daemonName, session.Cwd!, vendor, prompt,
            PermissionMode: HostedHarnessCatalog.PermissionModeFor(vendor, HostedHarnessCatalog.DefaultPermissionMode),
            CodexPosture: HostedHarnessCatalog.CodexPostureFor(vendor, HostedHarnessCatalog.DefaultCodexSandbox, HostedHarnessCatalog.DefaultCodexApproval),
            Resume: new ResumeLaunchPayload(session.SessionId, session.Cwd!));
    }
}
