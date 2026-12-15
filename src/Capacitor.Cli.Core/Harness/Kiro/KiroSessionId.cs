namespace Capacitor.Cli.Core.Harness.Kiro;

/// <summary>
/// A Kiro session id. Kiro CLI names a session by a bare UUID and KAS by <c>sess_</c> and a UUID; kcap
/// stores both by the UUID alone, because the server refuses a hyphenated id that is not a GUID.
/// </summary>
public static class KiroSessionId {
    public const string KasPrefix = "sess_";

    public static bool TryParse(string? raw, out Guid id) {
        id = default;
        if (string.IsNullOrEmpty(raw)) return false;

        var span = raw.AsSpan();
        if (span.StartsWith(KasPrefix, StringComparison.Ordinal)) span = span[KasPrefix.Length..];

        return Guid.TryParse(span, out id);
    }

    public static Guid? Parse(string? raw) => TryParse(raw, out var id) ? id : null;
}
