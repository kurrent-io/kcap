namespace Capacitor.Cli.Core.Harness.Antigravity;

/// <summary>
/// Where an Antigravity conversation sits in its tree, as the conversation's own database records it from its first
/// turn: <see cref="ParentConversationId"/> names the conversation that started it (an <c>invoke_subagent</c> call or
/// a <c>run_workflow</c> worker), and is null for a top-level conversation.
/// </summary>
public sealed record AntigravityLineage(string? ParentConversationId) {
    // trajectory_metadata_blob: field 5 is set only on a started conversation and names its parent; field 6 is the
    // tree's root, the conversation itself at the top. Pinned against real blobs, since Antigravity ships no .proto.
    const int FieldParentConversationId = 5;

    /// <summary>Decodes a <c>trajectory_metadata_blob.data</c> blob of conversation <paramref name="conversationId"/>.
    /// A parent that is not GUID-shaped, or is the conversation itself, reads as none.</summary>
    public static AntigravityLineage Decode(ReadOnlySpan<byte> blob, string conversationId) {
        var parent = AntigravityProtobuf.FindString(blob, FieldParentConversationId);

        return Guid.TryParse(parent, out var p) && !(Guid.TryParse(conversationId, out var self) && p == self)
            ? new AntigravityLineage(parent)
            : new AntigravityLineage((string?)null);
    }
}
