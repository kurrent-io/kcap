namespace Capacitor.Telemetry.Catalog;

/// <summary>
/// Decides what may be said about a command invocation. Allow-by-exception: an unrecognised verb
/// reports as `unknown` and an unrecognised subcommand is dropped.
/// </summary>
public static class CommandEvents {
    // Machine-driven surfaces: `hook` runs on every tool use of every recorded session, and the
    // rest are spawned by agents or long-lived processes rather than typed by a person.
    // `uninstall` is denylisted so the exit flush cannot recreate the config directory it just deleted.
    static readonly HashSet<string> Denylisted = new(StringComparer.Ordinal) {
        "hook", "watch", "mcp", "permission-request", "generate-whats-done", "generate-title",
        "set-title", "copilot-finalize", "cursor-verify-appendonly", "refresh-token", "muse-assistant", "grok-bot", "ide",
        "vibe-subagents",

        "uninstall",
    };

    // Every verb Program.cs dispatches, denylisted ones included: a token that is not a verb
    // (a path, a session id, a URL) is reported as `unknown`, never verbatim.
    static readonly HashSet<string> KnownVerbs = new(StringComparer.Ordinal) {
        "--help", "-h", "help", "--version", "-v",
        "errors", "recap", "sessions", "validate-plan", "eval", "login", "logout", "whoami",
        "daemon", "agent", "setup", "local", "plugin", "profile", "use", "status", "config",
        "ignore", "allow", "remap", "repos", "projects", "project", "update", "review", "mcp",
        "curate", "cleanup", "uninstall", "disable", "hide", "import", "watch",
        "copilot-finalize", "set-title", "hook", "cursor", "cursor-verify-appendonly",
        "generate-whats-done", "generate-title", "permission-request", "feedback", "refresh-token",
        "page", "artefact", "sharing", "muse-assistant", "grok-bot", "ide", "vibe-subagents",
    };

    // Verbs whose args[1] is a known literal rather than user data; every other verb reports no subcommand.
    static readonly Dictionary<string, HashSet<string>> Subcommands = new(StringComparer.Ordinal) {
        ["daemon"]  = new(StringComparer.Ordinal) { "start", "stop", "status", "restart", "logs", "consent", "reviewer" },
        ["plugin"]  = new(StringComparer.Ordinal) { "install", "remove", "install-recording", "remove-recording", "status" },
        ["config"]  = new(StringComparer.Ordinal) { "show", "set", "unset" },
        ["profile"] = new(StringComparer.Ordinal) { "list", "add", "remove", "show" },
        ["curate"]  = new(StringComparer.Ordinal) { "apply" },
        ["agent"]   = new(StringComparer.Ordinal) { "start", "stop", "list", "status" },
        ["page"]      = new(StringComparer.Ordinal) { "publish", "list", "share", "delete" },
        ["artefact"]  = new(StringComparer.Ordinal) { "publish", "list", "share", "delete" },
        ["sharing"]   = new(StringComparer.Ordinal) { "list", "candidates", "set", "remove" },
        ["local"]     = new(StringComparer.Ordinal) { "help", "status", "start", "stop", "restart", "logs", "open" },
    };

    /// <summary>Every verb the dispatch knows, in a stable order.</summary>
    public static IEnumerable<string> Verbs => KnownVerbs.Order(StringComparer.Ordinal);

    /// <summary>Every subcommand literal of any verb, in a stable order.</summary>
    public static IEnumerable<string> AllSubcommands =>
        Subcommands.Values.SelectMany(v => v).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);

    public static bool IsReportable(string command) => !Denylisted.Contains(command);

    /// <summary>The verb if it is a known one, otherwise `unknown`.</summary>
    public static string ReportableCommand(string command) => KnownVerbs.Contains(command) ? command : "unknown";

    public static string? Subcommand(string command, string[] args) {
        if (args.Length < 2) return null;
        if (!Subcommands.TryGetValue(command, out var known)) return null;

        return known.Contains(args[1]) ? args[1] : null;
    }
}
