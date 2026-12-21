using Capacitor.Cli.Core;

namespace Capacitor.Client.Mutation;

public enum MutationVerb {
    Install, Replace, StartVerified, DetachedStart, Reload, AccountAdd, AccountRemove, AccountRename, AccountRewire, AccountRefresh,
    InstallWindowsService,
    /// Windows: the daemon stops at a turn boundary before the updater replaces its install. Runs only through
    /// DaemonMutationLane.RunExclusiveAsync.
    StopForUpdate,
    /// The daemon stops for good before the app quits. Runs only through DaemonMutationLane.RunExclusiveAsync.
    StopForQuit,
    /// macOS: every launchd unit whose daemon lies inside <see cref="MutationRequest.RepointFrom"/> moves onto the daemon
    /// beside the lane's kcap. Its outcome reaches only its caller.
    Repoint
}

public static class MutationVerbExtensions {
    public static bool IsAccountVerb(this MutationVerb verb) =>
        verb is MutationVerb.AccountAdd or MutationVerb.AccountRemove or MutationVerb.AccountRename or MutationVerb.AccountRewire
            or MutationVerb.AccountRefresh;
}

/// <param name="RetireProfile">The profile the retired unit must be pinned to; set only with <paramref name="RetireServiceId"/>.</param>
/// <param name="Activate">A <see cref="MutationVerb.Replace"/> that also makes <paramref name="Profile"/> the active one.</param>
public sealed record MutationRequest(
    MutationVerb Verb, string Profile, string CanonicalServer, string DaemonName, string? RetireServiceId = null,
    AccountArgs? Account = null, string? RepointFrom = null, string? RetireProfile = null, bool Activate = false,
    string? RequestId = null);

/// The mutation lane maps every raw outcome onto exactly one case.
public abstract record MutationOutcome {
    /// Set on every outcome of an activating request, and on no other.
    public ActivationEvidence? Activation { get; init; }

    public sealed record Succeeded : MutationOutcome;
    public sealed record SucceededAfterTimeout : MutationOutcome;
    public sealed record AttentionSkew(string Detail) : MutationOutcome;
    public sealed record AttentionRepair(string Detail) : MutationOutcome;
    public sealed record UnconfirmedNoAttach : MutationOutcome;
    public sealed record Unconfirmed(string Detail) : MutationOutcome;
    public sealed record Refused(string Reason, RecoverySurface Surface) : MutationOutcome;
    public sealed record Failed(int ExitCode, string? Reason, RecoverySurface Surface) : MutationOutcome;
}

public sealed record OutcomeEnvelope(MutationRequest Request, MutationOutcome Outcome);
