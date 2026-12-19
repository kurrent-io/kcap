namespace Capacitor.App.ViewModels;

/// What a discard of a server-held row came to.
public enum QueuedDiscard {
    /// Nothing changed; the row stays.
    Kept,
    /// The server retired it.
    Discarded,
    /// The agent already has it, so the server keeps it to credit its transcript line, and the row only stops being
    /// tracked here. Unlike a withdrawn retry, it takes the attempts it replaced with it.
    Taken,
    /// An attached agent's session already has it. The row stays for its later delivery state, and asking again
    /// changes nothing.
    Held,
}
