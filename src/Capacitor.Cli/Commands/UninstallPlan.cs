using Capacitor.Cli.Core;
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
/// vendors kcap knows: a vendor whose own probe finds nothing kcap left there produces no line, and a line
/// names every file that vendor's removal edits.
/// </summary>
/// <remarks>
/// The probes are the ones <c>kcap plugin remove</c> branches on, the MCP ownership marker included: a "tools only"
/// install registers MCP servers and no hooks, and the removal still unregisters them. They stay here rather than on
/// <see cref="IHarness.IntegrationFiles"/>: adding the instructions markdown to the interface would also make the
/// desktop app's adoption scan treat those files as reference sites.
/// </remarks>
sealed class UninstallPlan(HarnessRegistry harnesses, UserHome home) {
    public IReadOnlyList<string> HarnessLines() {
        var lines = new List<string>();

        var claude = harnesses.Of<ClaudeHarness>().Paths;
        if (ClaudePluginInstaller.IsInstalled(claude.UserSettings))
            lines.Add(From([claude.UserSettings]));

        var codex = harnesses.Of<CodexHarness>().Paths;
        if (CodexHooksInstaller.ReferencesKcapHook(codex.UserHooksJson)
         || CodexConfigToml.HasMcpInstallRecord(codex.ConfigToml)
         || CodexConfigToml.HasHookTrustClaim(codex.ConfigToml))
            lines.Add(From([codex.UserHooksJson, codex.ConfigToml]));

        var cursor = harnesses.Of<CursorHarness>().Paths;
        if (CursorHooksInstaller.IsInstalled(cursor.UserHooksJson)
         || HarnessMcpProjections.Cursor.OwnsAnything(cursor.UserMcpJson, home))
            lines.Add(From([cursor.UserHooksJson, cursor.UserMcpJson]));

        var copilot = harnesses.Of<CopilotHarness>().Paths;
        if (CopilotHooksInstaller.IsInstalled(copilot.KcapHooksJson)
         || HarnessMcpProjections.Copilot.OwnsAnything(copilot.McpConfigJson, home)
         || AgentInstructionsWriter.IsInstalled(copilot.InstructionsMd))
            lines.Add(From([copilot.KcapHooksJson, copilot.McpConfigJson, copilot.InstructionsMd]));
        // Only kcap's own marker makes the setting kcap's to take back out.
        if (File.Exists(CopilotToolSearch.MarkerPath(copilot.SettingsJson)))
            lines.Add($"Turn Copilot tool search back off in {copilot.SettingsJson}");

        var gemini = harnesses.Of<GeminiHarness>().Paths;
        if (GeminiHooksInstaller.IsInstalled(gemini.SettingsJson)
         || HarnessMcpProjections.Gemini.OwnsAnything(gemini.SettingsJson, home)
         || AgentInstructionsWriter.IsInstalled(gemini.GeminiMd))
            lines.Add(From([gemini.SettingsJson, gemini.GeminiMd]));

        var kiro = harnesses.Of<KiroHarness>().Paths;
        if (KiroHooksInstaller.IsInstalled(kiro.KcapAgentJson)
         || HarnessMcpProjections.Kiro.OwnsAnything(kiro.SettingsMcpJson, home))
            lines.Add($"Remove {kiro.KcapAgentJson} and kcap entries from {kiro.SettingsMcpJson}, and restore the previous default Kiro agent");

        var pi = harnesses.Of<PiHarness>().Paths;
        if (PiExtensionInstaller.IsInstalled(pi.KcapExtension)
         || PiMcpExtensionInstaller.IsInstalled(pi.KcapMcpExtension)
         || AgentInstructionsWriter.IsInstalled(pi.AgentsMd))
            lines.Add(From([pi.KcapExtension, pi.KcapMcpExtension, pi.AgentsMd]));

        var openCode = harnesses.Of<OpenCodeHarness>().Paths;
        if (OpenCodeExtensionInstaller.IsInstalled(openCode.KcapPlugin)
         || HarnessMcpProjections.OpenCode.OwnsAnything(openCode.McpConfigJson, home)
         || AgentInstructionsWriter.IsInstalled(openCode.AgentsMd))
            lines.Add(From([openCode.KcapPlugin, openCode.McpConfigJson, openCode.AgentsMd]));

        var antigravity = harnesses.Of<AntigravityHarness>().Paths;
        if (AntigravityHooksInstaller.IsInstalled(antigravity.GlobalHooksJson)
         || HarnessMcpProjections.Antigravity.OwnsAnything(antigravity.McpConfigJson, home))
            lines.Add($"Remove {antigravity.PluginDir} (hooks.json, and plugin.json unless other hooks remain) and kcap entries from {antigravity.McpConfigJson}");

        var vibe = harnesses.Of<MistralVibeHarness>().Paths;
        if (MistralVibeHooksInstaller.IsInstalled(vibe.HooksToml)
         || MistralVibeConfigToml.OwnsAnything(vibe.ConfigToml))
            lines.Add(From([vibe.HooksToml, vibe.ConfigToml]));

        var grok = harnesses.Of<GrokHarness>().Paths;
        if (GrokHooksInstaller.IsInstalled(grok.KcapHooksJson))
            lines.Add(From([grok.KcapHooksJson]));

        var muse = harnesses.Of<MuseHarness>().Paths;
        if (MuseHooksInstaller.IsWired(muse.SettingsJson)
         || MuseSettingsJson.OwnsAnything(muse.SettingsJson, home))
            lines.Add(From([muse.SettingsJson]));

        return lines;
    }

    /// <summary>The git hook's line, when a global git config includes kcap's file or holds an entry older kcap
    /// wrote into it; null when there is nothing there.</summary>
    public static string? GitHookLine(GitHookInstaller gitHook, string configFile) =>
        gitHook.IsInstalled()
            ? $"Remove the kcap git hook in {gitHook.HookFilePath}, and its include from {configFile}"
            : null;

    /// <summary>What runs the local server, named by the service that manages it: on Windows that is a Scheduled
    /// Task or <c>kcap-service</c>, whichever this installation left in charge.</summary>
    public static string ServerUnit(LocalStack local) =>
        $"the {local.Service.Describe} {local.Service.Name(LocalServerUnit.ForInstallation(local.Root, 0))}";

    static string From(IReadOnlyList<string> files) => $"Remove kcap entries from {Join(files)}";

    static string Join(IReadOnlyList<string> files) =>
        files.Count <= 1 ? string.Concat(files) : $"{string.Join(", ", files.Take(files.Count - 1))} and {files[^1]}";
}
