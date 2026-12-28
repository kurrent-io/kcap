using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Capacitor.Cli.Core;

/// The session id the server files a session under: a GUID in any spelling collapses to its 32-hex
/// form, as does Kiro's KAS id (`sess_` and a UUID), and an opaque vendor id (an ACP `sess-1`) is kept as
/// written — stripping its dashes would name a session the server has never seen.
public static class SessionIds {
    const string KasPrefix = "sess_";

    public static string? Canonical(string? id) {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var trimmed = id.Trim();
        if (Guid.TryParse(trimmed, out var g)) return g.ToString("N");
        return KasGuid(trimmed) is { } kas ? kas.ToString("N") : trimmed;
    }

    /// The id a hosted session is sent to the server under. A KAS id becomes its UUID, which the hook already
    /// stores it by, because the server refuses a hyphenated id that is not a GUID; any other id is sent as given.
    public static string ForServer(string id) => KasGuid(id) is { } kas ? kas.ToString("N") : id;

    /// The canonical form of an id that may name a file as well as a session: a GUID, or OpenCode's `ses_` and letters
    /// and digits. Anything else could be a path, so it is refused.
    public static bool TryFileName(string? id, out string canonical) {
        canonical = Canonical(id) ?? "";

        return Guid.TryParseExact(canonical, "N", out _)
            || canonical.Length is > 4 and <= 128 && canonical.StartsWith("ses_", StringComparison.Ordinal) && canonical.AsSpan(4).IndexOfAnyExcept(LettersAndDigits) < 0;
    }

    static readonly SearchValues<char> LettersAndDigits = SearchValues.Create("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");

    static Guid? KasGuid(string id) =>
        id.StartsWith(KasPrefix, StringComparison.Ordinal) && Guid.TryParse(id.AsSpan(KasPrefix.Length), out var g) ? g : null;

    /// The id as a user pastes it back into `--session` or the vendor's own resume: a 32-hex id is a GUID its
    /// vendor wrote dashed. For printing only — the canonical form is what reaches the server and the disk.
    public static string Display(string id) =>
        id.Length == 32 && Guid.TryParseExact(id, "N", out var g) ? g.ToString("D") : id;

    /// Whether the session id a server reported names the session sent as <paramref name="sent"/>. A server
    /// with ACP id encoding on files a hyphenated opaque id under a token of it, and reports that token.
    public static bool SameSession(string? reported, string? sent) =>
        Canonical(reported) is { } id && Listings(sent).Contains(id);

    /// Every id a server may list the session sent as <paramref name="sent"/> under: its canonical form, or a token
    /// of it where the server encodes ACP ids. The server encodes the id as sent, so a KAS id's token is of its
    /// <c>sess_</c> form, not its UUID.
    public static IEnumerable<string> Listings(string? sent) {
        if (Canonical(sent) is not { } own) yield break;
        yield return own;
        var raw = sent!.Trim();
        if (raw != own) yield return ServerToken(raw);
        yield return ServerToken(own);
    }

    /// Must match the server's encoding byte for byte: `senc1` and the first 27 lowercase base32 characters
    /// of the id's SHA-256.
    public static string ServerToken(string id) {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz234567";
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(id));
        var token = new StringBuilder("senc1", 32);
        int buffer = 0, bits = 0;
        foreach (var b in digest) {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5 && token.Length < 32) {
                bits -= 5;
                token.Append(alphabet[(buffer >> bits) & 31]);
            }
        }
        return token.ToString();
    }
}
