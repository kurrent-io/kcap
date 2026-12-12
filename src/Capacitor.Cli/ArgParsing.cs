using Capacitor.Cli.Core;

namespace Capacitor.Cli;

static class ArgParsing {
    /// <summary>
    /// Resolves a positional sessionId from a command's argument list, falling
    /// back to the session id the environment names.
    /// Value-bearing flags (e.g. <c>--model sonnet</c>) must be declared via
    /// <paramref name="valueFlags"/> so their values aren't mistaken for the
    /// sessionId.
    /// </summary>
    internal static string? ResolveSessionId(string[] args, int skipCount = 1, string[]? valueFlags = null) =>
        PositionalSessionId(args, skipCount, valueFlags) ?? ResolveSessionIdFromEnv();

    /// <summary>The positional session id alone, never the environment's: for a command where the
    /// ambient session is the wrong default. Canonicalized as <see cref="SessionIds.Canonical"/> does, so the
    /// dashed id a listing prints and the vendor's resume takes names the same session as its 32-hex form.</summary>
    internal static string? PositionalSessionId(string[] args, int skipCount = 1, string[]? valueFlags = null) {
        var knownValueFlags = valueFlags is null or { Length: 0 }
            ? null
            : new HashSet<string>(valueFlags, StringComparer.Ordinal);

        for (var i = skipCount; i < args.Length; i++) {
            var token = args[i];
            if (token.StartsWith("--")) {
                if (knownValueFlags?.Contains(token) == true && i + 1 < args.Length) {
                    i++; // skip the value as well
                }

                continue;
            }

            return SessionIds.Canonical(token);
        }

        return null;
    }

    /// <summary>
    /// Resolves a sessionId purely from environment variables: <c>KCAP_SESSION_ID</c>, then
    /// <c>CODEX_THREAD_ID</c>, then Claude Code's own <c>CLAUDE_CODE_SESSION_ID</c>.
    /// The value is canonicalized as the server files sessions
    /// (<see cref="SessionIds.Canonical"/>): a GUID collapses to its 32-hex form and an opaque
    /// vendor id keeps its dashes, so an ambient id resolves exactly as an explicit one does.
    /// </summary>
    internal static string? ResolveSessionIdFromEnv() =>
        ResolveSessionIdFromEnv(Environment.GetEnvironmentVariable);

    /// <summary>
    /// Env-injected overload of <see cref="ResolveSessionIdFromEnv()"/>, so callers that
    /// resolve ambient session state can be unit-tested without mutating the process
    /// environment (which forces whole-class serialization).
    /// </summary>
    internal static string? ResolveSessionIdFromEnv(Func<string, string?> getEnv) {
        var kcapId = getEnv("KCAP_SESSION_ID");
        if (!string.IsNullOrWhiteSpace(kcapId))
            return SessionIds.Canonical(kcapId);

        var codexId = getEnv("CODEX_THREAD_ID");
        if (!string.IsNullOrWhiteSpace(codexId))
            return SessionIds.Canonical(codexId);

        // Last: Claude sets this in every child, so a Codex session started inside one inherits it.
        return SessionIds.Canonical(getEnv(HarnessRequesterContext.ClaudeSessionIdVar));
    }

    /// <summary>
    /// Validates that <paramref name="input"/> parses as a GUID and returns its
    /// canonical dashless 32-hex-character form. Use this at sites that consume
    /// the session ID as a filesystem path component (e.g. <c>kcap hide</c>,
    /// <c>kcap disable</c>), where slugs and path-traversal characters are
    /// not acceptable input.
    /// </summary>
    internal static bool TryNormalizeSessionGuid(string input, out string canonical) {
        if (Guid.TryParse(input, out var guid)) {
            canonical = guid.ToString("N");
            return true;
        }
        canonical = string.Empty;
        return false;
    }
}
