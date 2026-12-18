using System.Text.Json;
using System.Text.Json.Nodes;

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
        Root          = !string.IsNullOrEmpty(crewHome) ? crewHome : Path.Combine(kiroRoot, "crew");
        _home         = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(kiroRoot)) ?? kiroRoot;
        _defaultHooks = Path.Combine(kiroRoot, "hooks");
    }

    readonly string _home;
    readonly string _defaultHooks;

    /// <summary>Crew's state root (<c>~/.kiro/crew</c>), or <c>KIROCREW_HOME</c> when set.</summary>
    public string Root { get; }

    /// <summary>
    /// The folder Crew reads hooks from: its <c>agent.kiro_hooks_dir</c> setting when that resolves strictly inside
    /// the user's home, as Crew requires, else <c>~/.kiro/hooks</c>, which is fixed under the home rather than
    /// <c>KIRO_HOME</c>. Read each time, since the user can change the setting while kcap runs.
    /// </summary>
    public string HooksDir => ConfiguredHooksDir() ?? _defaultHooks;

    string? ConfiguredHooksDir() {
        var config = Path.Combine(Root, "config.json");
        if (!File.Exists(config)) return null;

        string? setting;

        try {
            setting = JsonNode.Parse(File.ReadAllTextShared(config).TrimStart('\uFEFF')) is JsonObject root
                   && root["agent"] is JsonObject agent
                   && agent["kiro_hooks_dir"] is JsonValue value
                   && value.TryGetValue(out string? text)
                ? text
                : null;
        } catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) {
            return null;
        }

        if (string.IsNullOrEmpty(setting) || setting.Contains('\0')) return null;

        var expanded = setting == "~" ? _home
            : setting.StartsWith("~/", StringComparison.Ordinal) || setting.StartsWith("~\\", StringComparison.Ordinal) ? Path.Combine(_home, setting[2..])
            : setting;
        if (!Path.IsPathFullyQualified(expanded)) return null;

        try {
            var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));

            // Crew judges where links lead, so a link out of the home is refused there and must be here.
            return Inside(PhysicalPath.Of(dir), PhysicalPath.Of(_home)) ? dir : null;
        } catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) {
            return null;
        }
    }

    static bool Inside(string dir, string home) =>
        Path.TrimEndingDirectorySeparator(dir).StartsWith(
            Path.TrimEndingDirectorySeparator(home) + Path.DirectorySeparatorChar,
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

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
