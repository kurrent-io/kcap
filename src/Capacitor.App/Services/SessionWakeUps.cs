namespace Capacitor.App.Services;

/// A session's pending wake-ups as the last successful read listed them: never empty, soonest first.
/// <paramref name="ReadAt"/> is when that read was sent, since the server answered at some point after it.
public sealed record SessionWakeUps(IReadOnlyList<PendingWakeUp> Items, DateTimeOffset ReadAt) {
    public PendingWakeUp Next => Items[0];

    public WakeUpPhase PhaseOf(PendingWakeUp item, DateTimeOffset now) =>
        now < item.FireAt ? WakeUpPhase.Upcoming
        : !item.Claimed && ReadAt >= item.FireAt + PendingWakeUps.SettleDelay ? WakeUpPhase.Overdue
        : WakeUpPhase.WakingUp;

    public bool SameAs(SessionWakeUps? other) =>
        other is not null && other.ReadAt == ReadAt && other.Items.SequenceEqual(Items);
}
