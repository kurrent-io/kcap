using System.Security.Cryptography;

namespace Capacitor.Cli.Core.Harness.Cursor;

/// <summary>
/// Prefix-hash comparison behind the recorder's <c>CursorRewriteGuard</c>. Append-only ⇔ length is
/// monotonically non-decreasing AND re-hashing the first L_earlier bytes at the later time
/// reproduces the earlier hash.
/// </summary>
public static class CursorAppendOnlyProbe {
    public readonly record struct Sample(long Length, string PrefixSha256);

    public static string Sha256Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static bool PrefixStable(Sample earlier, Sample later, ReadOnlySpan<byte> laterBytes) {
        if (later.Length < earlier.Length) return false;
        if (earlier.Length > laterBytes.Length) return false;
        var reHash = Sha256Hex(laterBytes[..(int)earlier.Length]);
        return string.Equals(reHash, earlier.PrefixSha256, StringComparison.Ordinal);
    }
}
