using System.Text;

namespace Capacitor.Tests.Helpers;

/// <summary>Protobuf wire bytes for decoder tests: varint and length-delimited fields only.</summary>
public static class ProtobufBytes {
    public static byte[] Varint(int field, ulong value) {
        var b = new List<byte>();
        WriteVarint(b, (ulong)field << 3);
        WriteVarint(b, value);
        return [.. b];
    }

    public static byte[] Message(int field, params byte[][] parts) {
        var payload = parts.SelectMany(p => p).ToArray();
        var b       = new List<byte>();
        WriteVarint(b, ((ulong)field << 3) | 2);
        WriteVarint(b, (ulong)payload.Length);
        b.AddRange(payload);
        return [.. b];
    }

    public static byte[] Utf8(int field, string text) => Message(field, Encoding.UTF8.GetBytes(text));

    /// <summary>An agy <c>gen_metadata.data</c> blob naming <paramref name="modelId"/> (field 19) and
    /// <paramref name="label"/> (field 21), with a counts message so it reads as a real generation.</summary>
    public static byte[] AgyGeneration(string? modelId, string? label = null) {
        var parts = new List<byte[]> { Message(4, Varint(2, 100), Varint(3, 10)) };
        if (modelId is not null) parts.Add(Utf8(19, modelId));
        if (label is not null) parts.Add(Utf8(21, label));
        return Message(1, [.. parts]);
    }

    /// <summary>An Antigravity <c>trajectory_metadata_blob.data</c> blob: field 6 is the tree's root, field 5 is set
    /// only on a started conversation and names its parent.</summary>
    public static byte[] AgyTrajectoryMetadata(string conversationId, string? parentConversationId) =>
        parentConversationId is null
            ? [.. Utf8(3, Guid.NewGuid().ToString()), .. Utf8(6, conversationId)]
            : [.. Utf8(3, Guid.NewGuid().ToString()), .. Utf8(5, parentConversationId), .. Utf8(6, parentConversationId)];

    /// <summary>An agy <c>steps.step_payload</c> blob for a tool step whose result text is <paramref name="text"/>.</summary>
    public static byte[] AgyToolStep(string text) =>
        Message(140, Message(1, Utf8(1, "Path"), Utf8(2, "/work/notes.txt")), Message(2, Utf8(1, text)));

    static void WriteVarint(List<byte> b, ulong v) {
        do {
            var x = (byte)(v & 0x7f);
            v >>= 7;
            if (v != 0) x |= 0x80;
            b.Add(x);
        } while (v != 0);
    }
}
