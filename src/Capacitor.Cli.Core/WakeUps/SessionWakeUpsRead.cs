namespace Capacitor.Cli.Core.WakeUps;

/// One read of a session's wake-ups, totalized.
public sealed record SessionWakeUpsRead(SessionWakeUpsReadKind Kind, IReadOnlyList<ListedWakeUpDto> WakeUps) {
    public static SessionWakeUpsRead Of(SessionWakeUpsReadKind kind) => new(kind, []);
}
