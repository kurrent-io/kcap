namespace Capacitor.App.Services;

/// The machine whose model catalog labels a session: the local daemon, one remote daemon (a name is
/// unique only per owner), or a machine the app cannot name.
public sealed record ModelHost(bool IsLocal, string? DaemonName, string? OwnerUserId) {
    public static readonly ModelHost Local = new(true, null, null);
    public static readonly ModelHost Unknown = new(false, null, null);

    /// An attached row names no daemon, and a placeholder no owner, so neither has a known machine.
    public static ModelHost Of(AgentRow row) => row.Origin switch {
        AgentOrigin.Local or AgentOrigin.Pending => Local,
        AgentOrigin.Remote when row is { MachineBadge: { Length: > 0 } name, OwnerUserId: { Length: > 0 } owner } => new(false, name, owner),
        _ => Unknown,
    };
}
