using System.Security.Cryptography;
using System.Text;

namespace Capacitor.Cli.Core;

/// The id a session keeps on every lane for its whole life. A session kcap launches gets one minted at launch; any other
/// session's is derived from the id the server files it under. Must match the server's <c>KcapSessionId</c> byte for byte.
public static class KcapSessionIds {
    /// Changing it renames every session kcap did not launch.
    static readonly Guid Namespace = new("fdb9a087-67d6-4da9-b47a-80254ac864d6");

    public static string Mint() => Guid.CreateVersion7().ToString("D");

    /// A UUIDv5 of the session id in the form the server files it under.
    public static string? Derive(string? sessionId) {
        if (SessionIds.Canonical(sessionId) is not { } canonical) return null;

        var name = Encoding.UTF8.GetBytes(canonical);
        var input = new byte[16 + name.Length];
        Namespace.TryWriteBytes(input, bigEndian: true, out _);
        name.CopyTo(input, 16);

        // UUIDv5 is defined over SHA-1; the id names a session and guards nothing.
#pragma warning disable CA5350
        var hash = SHA1.HashData(input)[..16];
#pragma warning restore CA5350
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash, bigEndian: true).ToString("D");
    }
}
