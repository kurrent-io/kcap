namespace Capacitor.App.Services;

/// A wake-up the server has not handed to its agent yet. A claimed one is being sent and can no longer be cancelled.
public sealed record PendingWakeUp(Guid WakeUpId, DateTimeOffset FireAt, string Prompt, bool Claimed);
