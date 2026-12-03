namespace Capacitor.Cli.Core.Harness.Claude;

/// <summary>
/// The variables a Claude Code session sets for its own children: its pid, effort, messaging socket and token, session
/// ids and ports. A process the daemon starts from inside that session inherits them and would read as its child and
/// reach its socket. Only these go: every other <c>CLAUDE_CODE_*</c> variable is the user's configuration of Claude.
/// A launch that sets one of these on purpose sets it after the scrub.
/// </summary>
public static class InheritedClaudeSession {
    public static readonly IReadOnlyList<string> Vars = [
        "CLAUDECODE",
        "CLAUDE_PID",
        "CLAUDE_EFFORT",
        "CLAUDE_ENV_FILE",
        "CLAUDE_CODE_ENTRYPOINT",
        "CLAUDE_CODE_EXECPATH",
        "CLAUDE_CODE_SESSION_ID",
        "CLAUDE_CODE_SESSION_ATTENDED",
        "CLAUDE_CODE_SESSION_ACCESS_TOKEN",
        "CLAUDE_CODE_REMOTE_SESSION_ID",
        "CLAUDE_CODE_CHILD_SESSION",
        "CLAUDE_CODE_MESSAGING_SOCKET",
        "CLAUDE_CODE_MESSAGING_TOKEN",
        "CLAUDE_CODE_SSE_PORT"
    ];

    /// <summary>Removes them whatever their case, as a Windows environment is case-insensitive.</summary>
    public static void Remove<T>(IDictionary<string, T> env) {
        foreach (var name in env.Keys.Where(k => Vars.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList()) env.Remove(name);
    }
}
