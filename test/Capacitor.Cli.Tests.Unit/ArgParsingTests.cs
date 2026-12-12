namespace Capacitor.Cli.Tests.Unit;

public class ArgParsingTests {
    [Test]
    [NotInParallel]
    public async Task PositionalSessionId_ignores_the_environment() {
        using var env = EnvScope.Exclusive("KCAP_SESSION_ID", "cccccccccccccccccccccccccccccccc");

        await Assert.That(ArgParsing.PositionalSessionId(["recap", "--continue"])).IsNull();
        await Assert.That(ArgParsing.PositionalSessionId(["recap", "--continue", "abc"])).IsEqualTo("abc");
        await Assert.That(ArgParsing.PositionalSessionId(["recap", "--get-turn", "3", "abc"], valueFlags: ["--get-turn"])).IsEqualTo("abc");
    }

    /// <summary>A GUID in any spelling names the session the server files under its 32-hex form, so the
    /// dashed id `kcap sessions` prints works when pasted back; an opaque vendor id keeps its dashes.</summary>
    [Test]
    [Arguments("34a36f6f-788b-475c-a464-49e62a0678f8", "34a36f6f788b475ca46449e62a0678f8")]
    [Arguments("34A36F6F-788B-475C-A464-49E62A0678F8", "34a36f6f788b475ca46449e62a0678f8")]
    [Arguments("34a36f6f788b475ca46449e62a0678f8", "34a36f6f788b475ca46449e62a0678f8")]
    [Arguments("sess-1", "sess-1")]
    [Arguments("ses_7f3a-b2", "ses_7f3a-b2")]
    public async Task PositionalSessionId_canonicalizes_a_guid_and_keeps_an_opaque_id(string typed, string expected) =>
        await Assert.That(ArgParsing.PositionalSessionId(["recap", typed])).IsEqualTo(expected);

    [Test]
    public async Task ResolveSessionId_returns_first_positional_when_no_flags() {
        var id = ArgParsing.ResolveSessionId(["eval", "sess-123"]);

        await Assert.That(id).IsEqualTo("sess-123");
    }

    [Test]
    public async Task ResolveSessionId_skips_boolean_flags_and_picks_positional() {
        var id = ArgParsing.ResolveSessionId(["recap", "--chain", "--full", "sess-abc"]);

        await Assert.That(id).IsEqualTo("sess-abc");
    }

    [Test]
    public async Task ResolveSessionId_skips_value_of_known_value_bearing_flag() {
        // The bug: without valueFlags, "sonnet" (the value of --model) was
        // returned as the sessionId.
        var id = ArgParsing.ResolveSessionId(
            ["eval", "--model", "sonnet", "sess-xyz"],
            valueFlags: ["--model"]
        );

        await Assert.That(id).IsEqualTo("sess-xyz");
    }

    [Test]
    public async Task ResolveSessionId_skips_multiple_value_flags() {
        var id = ArgParsing.ResolveSessionId(
            ["eval", "--model", "opus", "--threshold", "5000", "sess-zzz"],
            valueFlags: ["--model", "--threshold"]
        );

        await Assert.That(id).IsEqualTo("sess-zzz");
    }

    [Test]
    public async Task ResolveSessionId_handles_flags_after_positional() {
        // `kcap eval sess-abc --model sonnet` — positional before flags.
        var id = ArgParsing.ResolveSessionId(
            ["eval", "sess-abc", "--model", "sonnet"],
            valueFlags: ["--model"]
        );

        await Assert.That(id).IsEqualTo("sess-abc");
    }

    // These tests mutate the ambient session env vars and must not run in
    // parallel with each other (TUnit parallelizes by default).
    //
    // Every SessionEnvVarMutation test saves AND restores every one of them,
    // even when the test body only manipulates one. The test runner can be
    // invoked from inside an active agent session — Codex sets CODEX_THREAD_ID
    // and Claude Code CLAUDE_CODE_SESSION_ID process-wide — and any test that
    // reads the env would otherwise observe that leaked value as a fallback
    // session id and fail nondeterministically depending on where it was run.
    [Test]
    [NotInParallel(nameof(SessionEnvVarMutation))]
    public async Task ResolveSessionId_returns_env_fallback_when_only_flags_present() {
        var savedKap = Environment.GetEnvironmentVariable(CapacitorSessionIdEnvVar);
        var savedCdx = Environment.GetEnvironmentVariable(CodexThreadIdEnvVar);
        var savedCld = Environment.GetEnvironmentVariable(ClaudeSessionIdEnvVar);
        Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, null);
        Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      null);
        Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     null);

        try {
            var id = ArgParsing.ResolveSessionId(
                ["eval", "--model", "sonnet", "--chain"],
                valueFlags: ["--model"]
            );

            await Assert.That(id).IsNull();
        } finally {
            Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, savedKap);
            Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      savedCdx);
            Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     savedCld);
        }
    }

    [Test]
    [NotInParallel(nameof(SessionEnvVarMutation))]
    public async Task ResolveSessionId_honors_env_when_no_positional() {
        var savedKap = Environment.GetEnvironmentVariable(CapacitorSessionIdEnvVar);
        var savedCdx = Environment.GetEnvironmentVariable(CodexThreadIdEnvVar);
        var savedCld = Environment.GetEnvironmentVariable(ClaudeSessionIdEnvVar);
        Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, "envsess");
        Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      null);
        Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     null);

        try {
            var id = ArgParsing.ResolveSessionId(
                ["eval", "--model", "sonnet"],
                valueFlags: ["--model"]
            );

            await Assert.That(id).IsEqualTo("envsess");
        } finally {
            Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, savedKap);
            Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      savedCdx);
            Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     savedCld);
        }
    }

    const string CapacitorSessionIdEnvVar = "KCAP_SESSION_ID";
    const string CodexThreadIdEnvVar      = "CODEX_THREAD_ID";
    const string ClaudeSessionIdEnvVar    = "CLAUDE_CODE_SESSION_ID";
    const string SessionEnvVarMutation    = nameof(SessionEnvVarMutation);

    [Test]
    public async Task ResolveSessionId_does_not_eat_next_arg_when_flag_is_not_value_bearing() {
        // --chain is boolean; sess-abc must still be returned even if it
        // sits right after --chain.
        var id = ArgParsing.ResolveSessionId(
            ["eval", "--chain", "sess-abc"],
            valueFlags: ["--model"]
        );

        await Assert.That(id).IsEqualTo("sess-abc");
    }

    [Test]
    [NotInParallel(nameof(SessionEnvVarMutation))]
    public async Task ResolveSessionIdFromEnv_returns_null_when_neither_env_set() {
        var savedKap = Environment.GetEnvironmentVariable(CapacitorSessionIdEnvVar);
        var savedCdx = Environment.GetEnvironmentVariable(CodexThreadIdEnvVar);
        var savedCld = Environment.GetEnvironmentVariable(ClaudeSessionIdEnvVar);
        Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, null);
        Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      null);
        Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     null);

        try {
            var id = ArgParsing.ResolveSessionIdFromEnv();

            await Assert.That(id).IsNull();
        } finally {
            Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, savedKap);
            Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      savedCdx);
            Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     savedCld);
        }
    }

    [Test]
    [NotInParallel(nameof(SessionEnvVarMutation))]
    public async Task ResolveSessionIdFromEnv_keeps_an_opaque_kcap_env_id_unchanged() {
        var savedKap = Environment.GetEnvironmentVariable(CapacitorSessionIdEnvVar);
        var savedCdx = Environment.GetEnvironmentVariable(CodexThreadIdEnvVar);
        var savedCld = Environment.GetEnvironmentVariable(ClaudeSessionIdEnvVar);
        Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, "abc-def-123");
        Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      null);
        Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     null);

        try {
            var id = ArgParsing.ResolveSessionIdFromEnv();

            await Assert.That(id).IsEqualTo("abc-def-123");
        } finally {
            Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, savedKap);
            Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      savedCdx);
            Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     savedCld);
        }
    }

    [Test]
    [NotInParallel(nameof(SessionEnvVarMutation))]
    public async Task ResolveSessionIdFromEnv_keeps_an_opaque_codex_env_id_when_kcap_unset() {
        var savedKap = Environment.GetEnvironmentVariable(CapacitorSessionIdEnvVar);
        var savedCdx = Environment.GetEnvironmentVariable(CodexThreadIdEnvVar);
        var savedCld = Environment.GetEnvironmentVariable(ClaudeSessionIdEnvVar);
        Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, null);
        Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      "thread-uuid-1");
        Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     null);

        try {
            var id = ArgParsing.ResolveSessionIdFromEnv();

            await Assert.That(id).IsEqualTo("thread-uuid-1");
        } finally {
            Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, savedKap);
            Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      savedCdx);
            Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     savedCld);
        }
    }

    [Test]
    [NotInParallel(nameof(SessionEnvVarMutation))]
    public async Task ResolveSessionIdFromEnv_prefers_kcap_over_codex() {
        var savedKap = Environment.GetEnvironmentVariable(CapacitorSessionIdEnvVar);
        var savedCdx = Environment.GetEnvironmentVariable(CodexThreadIdEnvVar);
        var savedCld = Environment.GetEnvironmentVariable(ClaudeSessionIdEnvVar);
        Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, "kap-1");
        Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      "cdx-2");
        Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     null);

        try {
            var id = ArgParsing.ResolveSessionIdFromEnv();

            await Assert.That(id).IsEqualTo("kap-1");
        } finally {
            Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, savedKap);
            Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      savedCdx);
            Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     savedCld);
        }
    }

    [Test]
    [NotInParallel(nameof(SessionEnvVarMutation))]
    public async Task ResolveSessionIdFromEnv_treats_whitespace_kcap_as_unset_and_falls_back_to_codex() {
        var savedKap = Environment.GetEnvironmentVariable(CapacitorSessionIdEnvVar);
        var savedCdx = Environment.GetEnvironmentVariable(CodexThreadIdEnvVar);
        var savedCld = Environment.GetEnvironmentVariable(ClaudeSessionIdEnvVar);
        Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, "   ");
        Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      "cdx-3");
        Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     null);

        try {
            var id = ArgParsing.ResolveSessionIdFromEnv();

            await Assert.That(id).IsEqualTo("cdx-3");
        } finally {
            Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, savedKap);
            Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      savedCdx);
            Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     savedCld);
        }
    }

    [Test]
    [NotInParallel(nameof(SessionEnvVarMutation))]
    public async Task ResolveSessionId_falls_back_to_codex_env_when_no_args_and_no_kcap_env() {
        var savedKap = Environment.GetEnvironmentVariable(CapacitorSessionIdEnvVar);
        var savedCdx = Environment.GetEnvironmentVariable(CodexThreadIdEnvVar);
        var savedCld = Environment.GetEnvironmentVariable(ClaudeSessionIdEnvVar);
        Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, null);
        Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      "cdx-only");
        Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     null);

        try {
            var id = ArgParsing.ResolveSessionId(
                ["eval", "--model", "sonnet"],
                valueFlags: ["--model"]
            );

            await Assert.That(id).IsEqualTo("cdx-only");
        } finally {
            Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, savedKap);
            Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      savedCdx);
            Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     savedCld);
        }
    }

    /// The ambient id must land on the same key an explicit `session_id` does: an opaque vendor id
    /// keeps its dashes (stripping them names a session the server has never seen) and a GUID
    /// collapses to the 32-hex form the server files it under.
    [Test]
    [Arguments("sess-1", "sess-1")]
    [Arguments("fixed-conversation-id", "fixed-conversation-id")]
    [Arguments("1234abcd-56ef-78ab-90cd-1234567890ab", "1234abcd56ef78ab90cd1234567890ab")]
    public async Task ResolveSessionIdFromEnv_canonicalizes_like_the_server(string exported, string expected) {
        var id = ArgParsing.ResolveSessionIdFromEnv(key => key == "KCAP_SESSION_ID" ? exported : null);

        await Assert.That(id).IsEqualTo(expected);
    }

    /// Claude sets its own id in every child, which is the only one that reaches its `PowerShell`
    /// shell on Windows — the env file it sources is a POSIX one.
    [Test]
    [Arguments("1234abcd-56ef-78ab-90cd-1234567890ab", "1234abcd56ef78ab90cd1234567890ab")]
    [Arguments("sess-1", "sess-1")]
    public async Task ResolveSessionIdFromEnv_falls_back_to_claudes_own_id(string exported, string expected) {
        var id = ArgParsing.ResolveSessionIdFromEnv(key => key == ClaudeSessionIdEnvVar ? exported : null);

        await Assert.That(id).IsEqualTo(expected);
    }

    /// Ours first: a Codex session started inside Claude Code inherits Claude's variable unchanged,
    /// so it is the weakest claim of the three.
    [Test]
    [Arguments("KCAP_SESSION_ID", "kap-1")]
    [Arguments("CODEX_THREAD_ID", "cdx-2")]
    public async Task ResolveSessionIdFromEnv_prefers_our_claims_over_claudes_own_id(string winner, string expected) {
        var env = new Dictionary<string, string>(StringComparer.Ordinal) {
            [ClaudeSessionIdEnvVar] = "claude-3", [winner] = expected,
        };
        var id = ArgParsing.ResolveSessionIdFromEnv(key => env.GetValueOrDefault(key));

        await Assert.That(id).IsEqualTo(expected);
    }

    [Test]
    public async Task TryNormalizeSessionGuid_accepts_dashed_uuid_and_returns_dashless() {
        var ok = ArgParsing.TryNormalizeSessionGuid("01234567-89ab-cdef-0123-456789abcdef", out var canonical);
        await Assert.That(ok).IsTrue();
        await Assert.That(canonical).IsEqualTo("0123456789abcdef0123456789abcdef");
    }

    [Test]
    public async Task TryNormalizeSessionGuid_accepts_dashless_uuid_unchanged() {
        var ok = ArgParsing.TryNormalizeSessionGuid("0123456789abcdef0123456789abcdef", out var canonical);
        await Assert.That(ok).IsTrue();
        await Assert.That(canonical).IsEqualTo("0123456789abcdef0123456789abcdef");
    }

    [Test]
    public async Task TryNormalizeSessionGuid_rejects_slug() {
        var ok = ArgParsing.TryNormalizeSessionGuid("foo-bar-baz", out _);
        await Assert.That(ok).IsFalse();
    }

    [Test]
    public async Task TryNormalizeSessionGuid_rejects_path_traversal() {
        var ok = ArgParsing.TryNormalizeSessionGuid("../etc/passwd", out _);
        await Assert.That(ok).IsFalse();
    }

    [Test]
    public async Task TryNormalizeSessionGuid_rejects_empty() {
        var ok = ArgParsing.TryNormalizeSessionGuid("", out _);
        await Assert.That(ok).IsFalse();
    }

    [Test]
    [NotInParallel(nameof(SessionEnvVarMutation))]
    public async Task ResolveSessionId_canonicalizes_a_guid_kcap_env_fallback() {
        var savedKap = Environment.GetEnvironmentVariable(CapacitorSessionIdEnvVar);
        var savedCdx = Environment.GetEnvironmentVariable(CodexThreadIdEnvVar);
        var savedCld = Environment.GetEnvironmentVariable(ClaudeSessionIdEnvVar);
        Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, "1234abcd-56ef-78ab-90cd-1234567890ab");
        Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      null);
        Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     null);

        try {
            var id = ArgParsing.ResolveSessionId(
                ["eval", "--model", "sonnet"],
                valueFlags: ["--model"]
            );

            await Assert.That(id).IsEqualTo("1234abcd56ef78ab90cd1234567890ab");
        } finally {
            Environment.SetEnvironmentVariable(CapacitorSessionIdEnvVar, savedKap);
            Environment.SetEnvironmentVariable(CodexThreadIdEnvVar,      savedCdx);
            Environment.SetEnvironmentVariable(ClaudeSessionIdEnvVar,     savedCld);
        }
    }
}
