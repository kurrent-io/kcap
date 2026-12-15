using System.Text;

namespace Capacitor.Cli.Core.Harness.Antigravity;

/// <summary>A minimal protobuf wire reader for Antigravity's stored blobs, which ship no <c>.proto</c>: it reads varint
/// and length-delimited fields only, and any malformed input reads as an absent field.</summary>
public static class AntigravityProtobuf {
    /// <summary>The first length-delimited field numbered <paramref name="field"/>.</summary>
    public static bool TryFindMessage(ReadOnlySpan<byte> buf, int field, out ReadOnlySpan<byte> value) {
        var i = 0;
        while (i < buf.Length) {
            if (!TryReadTag(buf, ref i, out var fn, out var wt)) break;
            if (wt == 2) {
                if (!TryReadVarint(buf, ref i, out var len)) break;
                if (len > (ulong)(buf.Length - i)) break;
                var take = (int)len;
                if (fn == field) { value = buf.Slice(i, take); return true; }
                i += take;
            } else if (!SkipScalar(buf, ref i, wt)) {
                break;
            }
        }
        value = default;
        return false;
    }

    /// <summary>The first varint field numbered <paramref name="field"/>; null when absent or above <see cref="long.MaxValue"/>.</summary>
    public static long? FindVarint(ReadOnlySpan<byte> buf, int field) {
        var i = 0;
        while (i < buf.Length) {
            if (!TryReadTag(buf, ref i, out var fn, out var wt)) break;
            if (wt == 0) {
                if (!TryReadVarint(buf, ref i, out var v)) break;
                if (fn == field) return v > long.MaxValue ? null : (long)v;
            } else if (wt == 2) {
                if (!TryReadVarint(buf, ref i, out var len)) break;
                if (len > (ulong)(buf.Length - i)) break;
                i += (int)len;
            } else if (!SkipScalar(buf, ref i, wt)) {
                break;
            }
        }
        return null;
    }

    /// <summary>The UTF-8 text at <paramref name="path"/>, one field number per nesting level; null when any level is
    /// missing or the text is empty.</summary>
    public static string? FindString(ReadOnlySpan<byte> buf, params ReadOnlySpan<int> path) {
        var current = buf;
        foreach (var field in path) {
            if (!TryFindMessage(current, field, out current)) return null;
        }
        return current.IsEmpty ? null : Encoding.UTF8.GetString(current);
    }

    static bool TryReadTag(ReadOnlySpan<byte> buf, ref int i, out int fieldNumber, out int wireType) {
        fieldNumber = 0; wireType = 0;
        if (!TryReadVarint(buf, ref i, out var tag)) return false;
        fieldNumber = (int)(tag >> 3);
        wireType    = (int)(tag & 0x7);
        return true;
    }

    static bool SkipScalar(ReadOnlySpan<byte> buf, ref int i, int wireType) {
        switch (wireType) {
            case 0: return TryReadVarint(buf, ref i, out _);
            case 1: i += 8; return i <= buf.Length;
            case 5: i += 4; return i <= buf.Length;
            default: return false;
        }
    }

    static bool TryReadVarint(ReadOnlySpan<byte> buf, ref int i, out ulong value) {
        value = 0;
        var shift = 0;
        while (i < buf.Length) {
            var b = buf[i++];
            value |= (ulong)(b & 0x7f) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
            if (shift >= 64) return false;
        }
        return false;
    }
}
