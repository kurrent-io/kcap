using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Accounts;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.Harness.Copilot;
using Capacitor.Cli.Core.Harness.Cursor;
using Capacitor.Cli.Core.Harness.Gemini;
using Capacitor.Cli.Core.Harness.Grok;
using Capacitor.Cli.Core.Harness.Kiro;
using Capacitor.Cli.Core.Harness.MistralVibe;
using Capacitor.Cli.Core.Harness.Muse;
using Capacitor.Cli.Core.Harness.OpenCode;
using Capacitor.Cli.Core.Harness.Pi;
using Capacitor.Cli.Core.Instructions;
using Capacitor.Cli.Core.Mcp;
using Capacitor.Cli.LocalEdition;

namespace Capacitor.Cli.Commands;

/// <summary>
/// The per-harness lines <c>kcap uninstall</c> prints, built from the machine rather than from the list of
/// vendors kcap knows: a vendor whose own probes find nothing kcap left there produces no line, and a line names
/// only the files whose probe did.
/// </summary>
/// <remarks>
/// The probes are the ones <c>kcap plugin remove</c> branches on, the MCP ownership marker included: a "tools only"
/// install registers MCP servers and no hooks, and the removal still unregisters them. They stay here rather than on
/// <see cref="IHarness.IntegrationFiles"/>: adding the instructions markdown to the interface would also make the
/// desktop app's adoption scan treat those files as reference sites.
/// </remarks>
sealed class UninstallPlan(HarnessRegistry harnesses, UserHome home, AccountStore accounts) {
    public IReadOnlyList<string> HarnessLines() {
        var lines = new List<string>();

        var claude = harnesses.Of<ClaudeHarness>().Paths;
        // Registered accounts are unwired through their own layouts, so their settings files are the plan's too.
        var claudeFiles = ClaudeLayouts(claude).SelectMany(layout => Touched(
            (layout.UserSettings, ClaudePluginInstaller.IsInstalled(layout.UserSettings)
                                || ClaudeStatusLine.IsInstalled(layout.UserSettings)))).ToList();
        if (claudeFiles.Count > 0) lines.Add(From(Deduped(claudeFiles)));

        var codex = harnesses.Of<CodexHarness>().Paths;
        var codexFiles = CodexLayouts(codex).SelectMany(layout => Touched(
            (layout.UserHooksJson, CodexHooksInstaller.ReferencesKcapHook(layout.UserHooksJson)),
            (layout.ConfigToml, CodexConfigToml.HasMcpInstallRecord(layout.ConfigToml)
                             || CodexConfigToml.HasHookTrustClaim(layout.ConfigToml)))).ToList();
        if (codexFiles.Count > 0) lines.Add(From(Deduped(codexFiles)));

        var cursor = harnesses.Of<CursorHarness>().Paths;
        var cursorFiles = Touched(
            (cursor.UserHooksJson, CursorHooksInstaller.IsInstalled(cursor.UserHooksJson)),
            (cursor.UserMcpJson, HarnessMcpProjections.Cursor.OwnsAnything(cursor.UserMcpJson, home)));
        if (cursorFiles.Count > 0) lines.Add(From(cursorFiles));

        var copilot = harnesses.Of<CopilotHarness>().Paths;
        var copilotFiles = Touched(
            (copilot.KcapHooksJson, CopilotHooksInstaller.IsInstalled(copilot.KcapHooksJson)),
            (copilot.McpConfigJson, HarnessMcpProjections.Copilot.OwnsAnything(copilot.McpConfigJson, home)),
            (copilot.InstructionsMd, AgentInstructionsWriter.IsInstalled(copilot.InstructionsMd)));
        if (copilotFiles.Count > 0) lines.Add(From(copilotFiles));
        // Only kcap's own marker makes the setting kcap's to take back out.
        if (File.Exists(CopilotToolSearch.MarkerPath(copilot.SettingsJson)))
            lines.Add($"Turn Copilot tool search back off in {copilot.SettingsJson}");

        var gemini = harnesses.Of<GeminiHarness>().Paths;
        var geminiFiles = Touched(
            (gemini.SettingsJson, GeminiHooksInstaller.IsInstalled(gemini.SettingsJson)
                               || HarnessMcpProjections.Gemini.OwnsAnything(gemini.SettingsJson, home)),
            (gemini.GeminiMd, AgentInstructionsWriter.IsInstalled(gemini.GeminiMd)));
        if (geminiFiles.Count > 0) lines.Add(From(geminiFiles));

        var kiro  = harnesses.Of<KiroHarness>().Paths;
        var crew  = harnesses.Of<KiroHarness>().Crew;
        var kiroParts = new List<string>();
        if (KiroHooksInstaller.IsInstalled(kiro.KcapAgentJson))
            kiroParts.Add($"kcap's Kiro agent {kiro.KcapAgentJson}");
        if (HarnessMcpProjections.Kiro.OwnsAnything(kiro.SettingsMcpJson, home))
            kiroParts.Add($"kcap entries in {kiro.SettingsMcpJson}");
        if (KiroCrewHookInstaller.IsInstalled(crew.SpawnHookScript))
            kiroParts.Add($"the Kiro Crew hook {crew.SpawnHookScript}");

        var kiroLine = new List<string>();
        if (kiroParts.Count > 0) kiroLine.Add($"Remove {Join(kiroParts)}");
        // Kiro names its default agent after its agents/<name>.json file. The removal resets that key whenever it
        // still names kcap's agent, which a stale default does even with the agent file already gone.
        if (KiroSettings.ReadDefaultAgent(kiro.SettingsFile) == Path.GetFileNameWithoutExtension(kiro.KcapAgentJson))
            kiroLine.Add($"restore the previous default Kiro agent in {kiro.SettingsFile}");
        if (kiroLine.Count > 0) lines.Add(JoinClauses(kiroLine));

        var pi = harnesses.Of<PiHarness>().Paths;
        var piFiles = Touched(
            (pi.KcapExtension, PiExtensionInstaller.IsInstalled(pi.KcapExtension)),
            (pi.KcapMcpExtension, PiMcpExtensionInstaller.IsInstalled(pi.KcapMcpExtension)),
            (pi.AgentsMd, AgentInstructionsWriter.IsInstalled(pi.AgentsMd)));
        if (piFiles.Count > 0) lines.Add(From(piFiles));

        var openCode = harnesses.Of<OpenCodeHarness>().Paths;
        var openCodeFiles = Touched(
            (openCode.KcapPlugin, OpenCodeExtensionInstaller.IsInstalled(openCode.KcapPlugin)),
            (openCode.McpConfigJson, HarnessMcpProjections.OpenCode.OwnsAnything(openCode.McpConfigJson, home)),
            (openCode.AgentsMd, AgentInstructionsWriter.IsInstalled(openCode.AgentsMd)));
        if (openCodeFiles.Count > 0) lines.Add(From(openCodeFiles));

        var antigravity = harnesses.Of<AntigravityHarness>().Paths;
        var antigravityHooks = AntigravityHooksInstaller.IsInstalled(antigravity.GlobalHooksJson);
        var antigravityMcp   = HarnessMcpProjections.Antigravity.OwnsAnything(antigravity.McpConfigJson, home);
        if (antigravityHooks)
            lines.Add(antigravityMcp
                ? $"Remove {antigravity.PluginDir} (hooks.json, and plugin.json unless other hooks remain) and kcap entries from {antigravity.McpConfigJson}"
                : $"Remove {antigravity.PluginDir} (hooks.json, and plugin.json unless other hooks remain)");
        else if (antigravityMcp)
            lines.Add(From([antigravity.McpConfigJson]));

        var vibe = harnesses.Of<MistralVibeHarness>().Paths;
        var vibeFiles = Touched(
            (vibe.HooksToml, MistralVibeHooksInstaller.IsInstalled(vibe.HooksToml)),
            (vibe.ConfigToml, MistralVibeConfigToml.OwnsAnything(vibe.ConfigToml)));
        if (vibeFiles.Count > 0) lines.Add(From(vibeFiles));

        var grok = harnesses.Of<GrokHarness>().Paths;
        if (GrokHooksInstaller.IsInstalled(grok.KcapHooksJson))
            lines.Add(From([grok.KcapHooksJson]));

        var muse = harnesses.Of<MuseHarness>().Paths;
        if (MuseHooksInstaller.IsWired(muse.SettingsJson)
         || MuseSettingsJson.OwnsAnything(muse.SettingsJson, home))
            lines.Add(From([muse.SettingsJson]));

        return lines;
    }

    /// <summary>The project-scope files <c>--project</c> will edit, probed as the cleanup that edits them is: a file
    /// kcap never wired is not named.</summary>
    public static IReadOnlyList<string> ProjectLines(string projectRoot) {
        var lines = new List<string>();

        var claude = Path.Combine(projectRoot, ".claude", "settings.local.json");
        // The same gate as removal: an install marker beside the file is kcap's to take back out too.
        if (ClaudePluginInstaller.IsInstalled(claude)) lines.Add(From([claude]));

        var codex = Path.Combine(projectRoot, ".codex", "hooks.json");
        if (CodexHooksInstaller.ReferencesKcapHook(codex)) lines.Add(From([codex]));

        return lines;
    }

    /// <summary>What removing the git hook edits, as one phrase for the plan and the run's output: the hook file,
    /// and the include, entry or event entries each global config file that actually holds one. Null when nothing
    /// there holds or references the hook.</summary>
    public static string? GitHookTargets(GitHookInstaller gitHook) {
        var includes = gitHook.ConfigFilesWithInclude();
        // A file can hold both; its include already names it.
        var older    = gitHook.ConfigFilesWithOlderEntry().Where(file => !includes.Contains(file)).ToList();
        var events   = gitHook.ConfigFilesWithRemovableEvents()
            .Where(file => !includes.Contains(file) && !older.Contains(file)).ToList();

        // The hook file is deleted even when no git is installed to read the config files, so it counts on its own.
        if (includes.Count == 0 && older.Count == 0 && events.Count == 0 && !File.Exists(gitHook.HookFilePath)) return null;

        var parts = new List<string> { $"the kcap git hook in {gitHook.HookFilePath}" };
        if (includes.Count > 0) parts.Add($"its include from {Join(includes)}");
        if (older.Count > 0) parts.Add($"its entry in {Join(older)}");
        if (events.Count > 0) parts.Add($"its event entries in {Join(events)}");

        return JoinClauses(parts);
    }

    /// <summary>What runs the local server, named by the service that manages it: on Windows that is a Scheduled
    /// Task or <c>kcap-service</c>, whichever this installation left in charge.</summary>
    public static string ServerUnit(LocalStack local) =>
        $"the {local.Service.Describe} {local.Service.Name(LocalServerUnit.ForInstallation(local.Root, 0))}";

    /// <summary>The harness's own layout and every registered account's, which the removal unwires in turn.</summary>
    IEnumerable<ClaudePaths> ClaudeLayouts(ClaudePaths layout) =>
        [layout, .. Registered(HarnessId.Claude, layout.Home).Select(account => AccountLayouts.Claude(home, account.Directory))];

    /// <summary>The harness's own Codex layout and every registered account's.</summary>
    IEnumerable<CodexPaths> CodexLayouts(CodexPaths layout) =>
        [layout, .. Registered(HarnessId.Codex, layout.Home).Select(account => AccountLayouts.Codex(home, account.Directory))];

    /// <summary>The registry's accounts of a vendor other than its default directory, which the harness's own
    /// layout covers. An unreadable registry names none: the removal warns and leaves what it cannot read.</summary>
    IReadOnlyList<VendorAccount> Registered(HarnessId vendor, string defaultDirectory) =>
        [.. (accounts.TryLoad()?.Accounts ?? [])
            .Where(account => account.Vendor == vendor && !AccountDirectory.Same(account.Directory, defaultDirectory))];

    /// <summary>The files whose own probe found something, so a line names no file the removal leaves alone.</summary>
    static List<string> Touched(params (string File, bool Found)[] probes) =>
        [.. probes.Where(probe => probe.Found).Select(probe => probe.File)];

    /// <summary>One path per file, however many layouts name it.</summary>
    static List<string> Deduped(IEnumerable<string> files) =>
        [.. files.Distinct(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase)];

    static string From(IReadOnlyList<string> files) => $"Remove kcap entries from {Join(files)}";

    /// <summary>Phrases joined as clauses, with a serial comma: without it the last phrase reads as part of the path
    /// the phrase before it ends with.</summary>
    static string JoinClauses(IReadOnlyList<string> phrases) =>
        phrases.Count <= 1 ? string.Concat(phrases)
        : $"{string.Join(", ", phrases.Take(phrases.Count - 1))}, and {phrases[^1]}";

    static string Join(IReadOnlyList<string> files) =>
        files.Count <= 1 ? string.Concat(files) : $"{string.Join(", ", files.Take(files.Count - 1))} and {files[^1]}";
}
