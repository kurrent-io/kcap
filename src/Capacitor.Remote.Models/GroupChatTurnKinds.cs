namespace Capacitor.Remote.Models;

/// A group turn's kind.
public static class GroupChatTurnKinds {
    public const string Main = "main";
    public const string Handoff = "handoff";
    /// A guest's first prompt as it joins. Its message id is <see cref="Guid.Empty"/>: never rendered, never a message.
    public const string Introduce = "introduce";
    /// A question to a guest about one message; the guest answers read-only.
    public const string Ask = "ask";
}
