namespace Capacitor.Client;

public static class QueuedInputDiscard {
    /// <summary>The words the server's refusal carries when the agent already took the message.</summary>
    public const string AlreadyTaken = "The agent already has that message";

    /// <summary>A hosted agent's refusal only. An attached agent's is worded differently and keeps the message queued: its
    /// later delivery state, a rejection among them, still has to reach the sender.</summary>
    public static bool IsAlreadyTaken(HubCallOutcome outcome) =>
        outcome is { Result: HubCallResult.Failed, Reason: { } reason } && reason.Contains(AlreadyTaken, StringComparison.Ordinal);

    /// <summary>The words an attached agent's refusal carries, whatever the server calls the session.</summary>
    public const string HeldBySession = "session already has that message";

    /// <summary>An attached agent's session took the message. It stays queued, and no retry will discard it.</summary>
    public static bool IsHeldBySession(HubCallOutcome outcome) =>
        outcome is { Result: HubCallResult.Failed, Reason: { } reason } && reason.Contains(HeldBySession, StringComparison.Ordinal);
}
