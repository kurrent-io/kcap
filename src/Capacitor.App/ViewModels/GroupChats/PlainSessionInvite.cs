namespace Capacitor.App.ViewModels.GroupChats;

/// Invite on a host outside a group: the first invite creates the group around the host, which stays main.
/// <param name="Offered">Whether Continue with is offered on the host; a first invite has the same eligibility.</param>
/// <param name="DaemonName">The host's daemon, which the new group is pinned to.</param>
public sealed record PlainSessionInvite(string HostAgentId, IObservable<bool> Offered, IObservable<string> DaemonName);
