namespace Capacitor.Cli.Daemon.Services;

/// <summary>
/// The Claude Code session a daemon started from inside one inherits: its messaging socket and token, its pid and
/// effort, whether it is attended. Left in a hosted agent's environment, the agent reads as that session's child and
/// can reach its socket. The variables that configure Claude for the user (a Bedrock, Vertex or Foundry account, an
/// OAuth token) stay. A launch that sets one of these on purpose sets it after the scrub.
/// </summary>
internal static class InheritedClaudeSession {
    static readonly string[] Names   = ["CLAUDECODE", "CLAUDE_PID", "CLAUDE_EFFORT"];
    const           string   Prefix  = "CLAUDE_CODE_";
    static readonly string[] Configs = ["CLAUDE_CODE_USE_", "CLAUDE_CODE_SKIP_", "CLAUDE_CODE_OAUTH_TOKEN"];

    public static bool Is(string name) =>
        Names.Contains(name, StringComparer.OrdinalIgnoreCase)
     || name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
     && !Configs.Any(config => name.StartsWith(config, StringComparison.OrdinalIgnoreCase));

    public static void Remove<T>(IDictionary<string, T> env) {
        foreach (var name in env.Keys.Where(Is).ToList()) env.Remove(name);
    }
}
