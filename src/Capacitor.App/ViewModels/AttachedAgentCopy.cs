namespace Capacitor.App.ViewModels;

/// What the app says of an attached agent: a Claude Code session on its owner's machine, which kcap steers through the
/// owner's daemon rather than hosts. It may run in a terminal or in the Claude desktop app, and nothing tells the daemon
/// which, so none of this names either. The web and mobile apps show most of these word for word, and a change to one
/// of those has to be made there too.
public static class AttachedAgentCopy {
    public const string SteeredSession = "Steered session";
    public const string SteeredSessionTip = "A Claude Code session on its owner's machine, steered through their daemon";
    public const string DisconnectSteering = "Disconnect steering";
    public const string DisconnectFailed = "Failed to disconnect steering";
    public const string WaitingForApproval = "Waiting for approval in the session";
    public const string WaitingForAnswer = "Waiting for an answer in the session";
    public const string AlsoWaitingInSession = "Also waiting in the session";
    public const string AnsweredInSession = "Answered in the session";
    /// An attached agent that is gone: the steering ended, while its Claude Code session may still run.
    public const string SteeringEnded = "Steering ended";
    public const string InterruptWhereItRuns = "Interrupt it where it runs";
    public const string NoFiles = "files can't be sent to a steered session";
    /// The daemon's own row for the session, shown while the server's isn't: only the server can send to it.
    public const string NotListed = "Messages reach a steered session through the server, which isn't listing this one";

    /// Discarding a message the server still holds for an attached agent cancels it: the server gates its handover.
    public const string DiscardCancels = "Cancel this message. It hasn't reached the session, so it never will.";

    public const string WaitingForTheTurn = "Waiting for the turn to end";
    public const string Delivered = "Delivered";
    public const string SendAgain = "Not delivered, send again";
    public const string DeliveryUnknown = "Delivery unknown, check the session before sending again";

    /// The state as the app reads it: null while a hosted send is in flight, and for a state this build does not know,
    /// so that either shows as a hosted message does.
    public static string? Known(string? state) =>
        state is "held" or "with_mod" or "delivered" or "rejected" or "unconfirmed" ? state : null;

    /// Only a message that cannot land tells the sender to send again, and only where sending again could land.
    public static string? Delivery(string? state, string? reason) => Known(state) switch {
        "held" or "with_mod" => WaitingForTheTurn,
        "delivered"          => Delivered,
        "unconfirmed"        => DeliveryUnknown,
        // A reason with a space is the daemon's own sentence, shown as it stands.
        "rejected"           => reason is { Length: > 0 } prose && prose.Contains(' ') ? prose : reason switch {
            "stopped"                 => "Not delivered, the session was interrupted",
            "command"                 => "Not delivered, commands can only be run in the session itself",
            "unconfirmed"             => "Not delivered, an earlier message's delivery is still unknown",
            "attachments_unsupported" => "Not delivered, files can't be sent to a steered session",
            _                         => SendAgain,
        },
        _ => null,
    };

    /// Delivered or not, as far as the server can tell: no longer waiting for the agent.
    public static bool IsSettled(string? state) => Known(state) is "delivered" or "rejected" or "unconfirmed";

    /// The sender discarded it, so nothing about it is owed them: no notice, and no send-again.
    public static bool DiscardedBySender(string? state, string? reason) => Known(state) == "rejected" && reason == "discarded";

    /// A settled state the sender has to act on.
    public static bool NeedsSender(string? state) => Known(state) is "rejected" or "unconfirmed";
}
