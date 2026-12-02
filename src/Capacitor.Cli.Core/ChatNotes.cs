using Capacitor.Models.Transcripts.Harness.Claude;
using Capacitor.Models.Transcripts.UserMessages;

namespace Capacitor.Cli.Core;

/// The system notes every vendor's chat rules show for a user-channel message that is not the person's.
public static class ChatNotes {
    /// What the trigger said, without its frame; the label says who sent it.
    public static AcpEventEnvelope Trigger(AcpEventEnvelope envelope, UserMessageClass cls, string text) {
        var peer = cls.Label == UserMessageClassifier.PeerSession;

        return envelope with {
            Kind     = AcpEventKind.SystemNote,
            Text     = TriggerFrame.Unframed(text),
            ToolKind = peer ? ChatDisplayKind.PeerSession : ChatDisplayKind.Trigger,
            ToolName = peer && TriggerFrame.Sender(text) is { } sender ? $"Message from {sender}" : cls.Label,
        };
    }

    /// A group chat envelope that passed the shared conversation on with no message of the person's.
    public static AcpEventEnvelope? Unspoken(AcpEventEnvelope envelope, UserMessageClass cls) =>
        cls.Label == UserMessageClassifier.SharedConversation ? envelope with { Kind = AcpEventKind.SystemNote, Text = cls.Label } : null;

    public static AcpEventEnvelope Interrupted(AcpEventEnvelope envelope) =>
        envelope with { Kind = AcpEventKind.SystemNote, Text = "", ToolKind = ChatDisplayKind.Interrupted };
}
