namespace Capacitor.Cli.Core.Harness.Kiro;

/// <summary>
/// Filesystem layout for Kiro Crew, the desktop app that runs its bundled KAS engine for each chat and
/// sub-agent. Crew runs the hooks it finds in <see cref="HooksDir"/> and reads skills only from
/// <see cref="SkillsDir"/>.
/// </summary>
public sealed class KiroCrewPaths {
    /// <param name="kiroRoot">The <c>~/.kiro</c> Crew resolves from the user's home.</param>
    /// <param name="crewHome"><c>KIROCREW_HOME</c>, when set.</param>
    public KiroCrewPaths(string kiroRoot, string? crewHome) {
        Root     = !string.IsNullOrEmpty(crewHome) ? crewHome : Path.Combine(kiroRoot, "crew");
        HooksDir = Path.Combine(kiroRoot, "hooks");
    }

    /// <summary>Crew's state root (<c>~/.kiro/crew</c>), or <c>KIROCREW_HOME</c> when set.</summary>
    public string Root { get; }

    /// <summary>
    /// Crew's default hook-script directory (<c>~/.kiro/hooks</c>), fixed under the user's home rather
    /// than <c>KIRO_HOME</c>. A user who points Crew's <c>agent.kiro_hooks_dir</c> elsewhere is not
    /// covered.
    /// </summary>
    public string HooksDir { get; }

    /// <summary>kcap's <c>agentSpawn</c> hook: a script on macOS and Linux, a hook file on Windows, which
    /// runs no <c>.sh</c> script.</summary>
    public string SpawnHook => Path.Combine(HooksDir, OperatingSystem.IsWindows() ? "kcap-spawn.json" : "kcap-spawn.sh");

    /// <summary>The skills root Crew reads (<c>&lt;root&gt;/skills/&lt;name&gt;/SKILL.md</c>).</summary>
    public string SkillsDir => Path.Combine(Root, "skills");

    /// <summary>One directory per sub-agent, holding <c>state.json</c> and, once it finishes, <c>tombstone.json</c>.</summary>
    public string SubagentsDir => Path.Combine(Root, "subagents");

    /// <summary>Crew's chat-to-Kiro-session map: <c>{chat key: {sid, discarded_sid}}</c>.</summary>
    public string SessionMapJson => Path.Combine(Root, "session_map.json");

    /// <summary>A chat's transcript, its first line the chat's metadata. Crew names it by the chat's key with
    /// every character outside letters, digits, <c>_</c>, <c>-</c> and <c>.</c> replaced.</summary>
    public string ChatTranscript(string chatKey) =>
        Path.Combine(Root, "sessions", string.Concat(chatKey.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' ? c : '_')) + ".jsonl");

    /// <summary>Whether Crew has run here — it creates its root on first launch.</summary>
    public bool IsPresent() => Directory.Exists(Root);
}
