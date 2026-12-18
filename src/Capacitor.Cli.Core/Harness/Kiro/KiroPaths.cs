namespace Capacitor.Cli.Core.Harness.Kiro;

/// <summary>
/// Filesystem layout for AWS Kiro CLI (the bun/TUI terminal coding agent). Kiro
/// keeps everything under <c>~/.kiro</c> (relocatable via <c>KIRO_HOME</c>):
/// <list type="bullet">
///   <item><b>Sessions</b> — <c>~/.kiro/sessions/cli/{id}.jsonl</c> (append-only
///     conversation log, one JSON object per line) plus a sibling
///     <c>{id}.json</c> (metadata: cwd, model, title, timestamps). The kcap
///     watcher tails the <c>.jsonl</c> directly and <c>kcap import --kiro</c>
///     replays it — there is no SQLite to read (Kiro also writes a
///     <c>data.sqlite3</c>, but the JSONL is written for every session, so kcap
///     ignores the DB).</item>
///   <item><b>Agents</b> — <c>~/.kiro/agents/*.json</c>; kcap installs its
///     lifecycle hooks into <see cref="KcapAgentJson"/>.</item>
/// </list>
/// </summary>
public sealed class KiroPaths {
    public KiroPaths(UserHome home, string? kiroHome) =>
        ConfigRoot = !string.IsNullOrEmpty(kiroHome) ? kiroHome : Path.Combine(home.Path, ".kiro");


    /// <summary>Kiro's config root (<c>~/.kiro</c>), or <c>KIRO_HOME</c> when set.</summary>
    public string ConfigRoot { get; }

    /// <summary>Every session Kiro keeps (<c>~/.kiro/sessions</c>): Kiro CLI's in <see cref="SessionsDir"/>,
    /// KAS's in per-workspace directories beside it (<see cref="KiroKasSessions"/>).</summary>
    public string SessionsRoot => Path.Combine(ConfigRoot, "sessions");

    /// <summary>Kiro CLI's per-session JSONL store: <c>~/.kiro/sessions/cli</c>.</summary>
    public string SessionsDir => Path.Combine(SessionsRoot, "cli");

    /// <summary>The log a session writes: its KAS <c>messages.jsonl</c> when KAS holds it, else its Kiro CLI
    /// log, which need not exist yet.</summary>
    public string TranscriptPath(Guid sessionId) =>
        KiroKasSessions.Find(SessionsRoot, sessionId) is { } kas
            ? KiroKasSessions.MessagesPath(kas)
            : SessionJsonl(sessionId.ToString("D"));

    /// <summary>The id <c>session/load</c> reopens the session under, or null when Kiro keeps no session that a
    /// reload would continue on the server under <paramref name="serverId"/>. Kiro answers a load of an id it does
    /// not know with an empty session, not an error, so the id must come from its store. The server files a KAS
    /// session by its UUID, or by a token of its <c>sess_</c> id where it encodes ACP ids.</summary>
    public string? AcpSessionId(string serverId) {
        if (!Guid.TryParse(serverId, out var id))
            return KiroKasSessions.Enumerate(SessionsRoot).Select(s => KiroKasSessions.DirName(s.Id)).FirstOrDefault(s => SessionIds.SameSession(serverId, s));

        if (File.Exists(SessionJsonl(id.ToString("D")))) return id.ToString("D");

        return KiroKasSessions.Find(SessionsRoot, id) is not null ? KiroKasSessions.DirName(id) : null;
    }

    /// <summary>Conversation log for a session id (the dashed UUID Kiro names the file with).</summary>
    public string SessionJsonl(string sessionId) => Path.Combine(SessionsDir, $"{sessionId}.jsonl");

    /// <summary>Metadata sibling for a session id (cwd / model / title / timestamps).</summary>
    public string SessionJson(string sessionId) => Path.Combine(SessionsDir, $"{sessionId}.json");

    /// <summary>User-level agent config dir (<c>~/.kiro/agents</c>).</summary>
    public string AgentsDir => Path.Combine(ConfigRoot, "agents");

    /// <summary>
    /// Kiro CLI settings file (<c>~/.kiro/settings/cli.json</c>). Holds dotted
    /// keys like <c>chat.defaultModel</c> and <c>chat.defaultAgent</c> — the
    /// latter is what <c>kiro-cli agent set-default</c> writes, and what kcap
    /// flips to its cloned agent so hooks fire for every session.
    /// </summary>
    public string SettingsFile => Path.Combine(ConfigRoot, "settings", "cli.json");

    /// <summary>Kiro's user-level MCP config (<c>~/.kiro/settings/mcp.json</c>) — a plain
    /// <c>mcpServers</c> merge, independent of the agent-hooks file.</summary>
    public string SettingsMcpJson => Path.Combine(ConfigRoot, "settings", "mcp.json");

    /// <summary>
    /// Global skills dir Kiro agents read (<c>~/.kiro/skills</c>). The default agent's
    /// <c>resources</c> include <c>skill:///&lt;home&gt;/.kiro/skills/*/SKILL.md</c>, so kcap installs
    /// its skills here to steer Kiro toward the kcap MCP tools (Kiro does not read the
    /// agent-agnostic <c>~/.agents/skills</c>). Mirrors <c>AntigravityPaths.SkillsDir</c>.
    /// </summary>
    public string SkillsDir => Path.Combine(ConfigRoot, "skills");

    /// <summary>The repository-local skills tree, relative to a session's anchor.</summary>
    public static string RepoSkillsRelativePath { get; } = Path.Combine(".kiro", "skills");

    /// <summary>
    /// kcap's owned agent-hooks file. Mirrors the Copilot model: kcap owns its own
    /// file rather than merging into a user agent, so removal is a clean delete.
    /// Kiro reads every <c>agents/*.json</c>, so the lifecycle hooks here apply to
    /// Kiro sessions.
    /// </summary>
    public string KcapAgentJson => Path.Combine(AgentsDir, "kcap.json");

    /// <summary>The running process's name — a real binary, so an exact match.</summary>
    public const string ProcessName = "kiro-cli";

    /// <summary>Whether Kiro has run here — it creates this tree on first run.</summary>
    public bool HasUserData() => Directory.Exists(ConfigRoot);
}
