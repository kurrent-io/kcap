namespace Capacitor.Cli.Core.LocalIpc;

/// The text of an agent message so far, while the agent writes it: redacted, and short of the word
/// being written. ItemId names the message, and the finished message in the agent's transcript
/// carries the same id.
public sealed record LiveReply(string ItemId, string Text) {
    public const string Capability = "live-reply/1";
}
