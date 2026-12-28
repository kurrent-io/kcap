using System.Collections.Frozen;
using Capacitor.Cli.Core;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.Harness.Copilot;
using Capacitor.Cli.Core.Harness.Kiro;
using Capacitor.Cli.Core.Harness.OpenCode;
using Capacitor.Cli.Core.Mcp;
using Capacitor.Cli.Core.Instructions;
using Capacitor.Cli.Core.Toml;
using Spectre.Console;

namespace Capacitor.Cli.Commands;

/// <summary>
/// Pure logic for the "harnesses" step of <c>kcap setup</c>. All I/O
/// (filesystem, console, prompts) flows through injected delegates so tests
/// can drive every branch without touching ~/.claude, ~/.codex, or AnsiConsole.
/// </summary>
internal static class CodingAgentsStep {
    // New-vendor fields are appended with defaults so existing (named-arg) call
    // sites and the broad CodingAgentsStep test suite compile unchanged. Gemini,
    // Kiro, and Pi were all added after the original four vendors.
    internal record Options(bool SkipClaude, bool SkipCodex, bool SkipCursor, bool SkipCopilot, bool NoPrompt, bool SkipGemini = false, bool SkipKiro = false, bool SkipPi = false, bool SkipOpenCode = false, bool SkipCodexNetworkAccess = false, bool SkipAntigravity = false, bool SkipCursorMcp = false, bool SkipCopilotMcp = false, bool SkipCopilotInstructions = false, bool SkipGeminiMcp = false, bool SkipGeminiInstructions = false, bool SkipAntigravityMcp = false, bool SkipAntigravityInstructions = false, bool SkipAntigravitySkills = false, bool SkipOpenCodeMcp = false, bool SkipOpenCodeInstructions = false, bool SkipKiroMcp = false, bool SkipKiroSkills = false, bool SkipPiMcp = false, bool SkipPiInstructions = false,
            // Single unified install-consent decision (replaces the nine per-vendor prompts —
            // see SetupDecisions.DecideInstallAgents). Defaults true so the pre-existing test
            // suite (which never set this) stays source- and behavior-compatible; SetupCommand
            // always sets it explicitly from the single detected-agents prompt.
            bool InstallAgents = true,
            // Whether capture and tools were answered SEPARATELY, which only the browser's Agents
            // screen does. Off for the terminal path, and that is the point: `--skip-<vendor>-hooks`
            // has always meant "leave this vendor alone", scripts pass it expecting no writes, and
            // `--no-prompt` gives them no consent moment in which to be told otherwise. Turning a
            // skip flag into something that writes MCP config would be a silent reversal.
            bool ToolsIndependentOfCapture = false,
            bool SkipMistralVibe = false, bool SkipMistralVibeMcp = false, bool SkipGrok = false,
            bool SkipMuse = false, bool SkipCopilotToolSearch = false, bool SkipGrokMcp = false, bool SkipMuseMcp = false);

    /// <param name="ClaudeHooksViaPowerShell">Windows with no Git Bash Claude can find: Claude then starts every shell-form
    /// hook through PowerShell, whose start-up alone can spend a short hook's whole time limit.</param>
    /// <param name="KiroCli">Whether <c>kiro-cli</c> is on PATH. Kiro is detected by its IDE or its data too, but only
    /// the CLI can clone the default agent kcap's hooks ride on.</param>
    /// <param name="KiroAgentCloned">Whether kcap's Kiro agent is already cloned: a refresh of it needs no
    /// <c>kiro-cli</c>, and still makes it the default agent.</param>
    internal record DetectedAgents(bool Claude, bool Codex, bool Cursor, bool Copilot, bool Gemini = false, bool Kiro = false, bool Pi = false, bool OpenCode = false, bool Antigravity = false, bool Vibe = false, bool Grok = false, bool Muse = false, bool ClaudeHooksViaPowerShell = false, string? CopilotHostApp = null, bool KiroCli = false, bool KiroAgentCloned = false);

    internal record Paths(
            string  ClaudeSettingsPath,
            string  ClaudeScopeLabel,
            string? PluginDir,
            string  CodexHooksPath,
            string  CursorHooksPath,
            string  CopilotHooksPath,
            string  GeminiSettingsPath,
            string  AgentsSkillsDir,
            string  LegacyCodexSkillsDir,
            string  KiroHooksPath = "",
            string  PiExtensionPath = "",
            string  OpenCodeExtensionPath = "",
            string  CodexConfigTomlPath = "",
            string  AntigravityHooksPath = "",
            string  CursorMcpPath = "",
            string  CopilotMcpPath = "",
            string  CopilotInstructionsPath = "",
            string  GeminiInstructionsPath = "",
            string  AntigravityMcpPath = "",
            string  AntigravityInstructionsPath = "",
            string  AntigravitySkillsDir = "",
            string  OpenCodeMcpPath = "",
            string  OpenCodeInstructionsPath = "",
            string  KiroMcpPath = "",
            string  KiroSkillsDir = "",
            string  KiroCrewHookScript = "",
            string  KiroCrewSkillsDir = "",
            string  PiMcpExtensionPath = "",
            string  PiAgentsMdPath = "",
            string  VibeHooksPath = "",
            string  VibeConfigPath = "",
            string  GrokHooksPath = "",
            string  CopilotSettingsPath = "",
            string  GrokConfigPath = "",
            string  MuseSettingsPath = ""
        );

    internal record Installers(
            Func<string /*settingsPath*/, string /*pluginDir*/, SettingsEdit> InstallClaudePlugin,
            Func<string /*hooksPath*/, SettingsEdit>                  InstallCodexHooks,
            Func<string /*hooksPath*/, SettingsEdit>                  InstallCursorHooks,
            Func<string /*hooksPath*/, SettingsEdit>                  InstallCopilotHooks,
            Func<string /*settingsPath*/, SettingsEdit>               InstallGeminiHooks,
            Func<bool>                                                CapacitorOnPath,
            Func<string /*srcDir*/, string /*dstDir*/, SkillsInstallFailure?> InstallAgentSkills,
            Func<string /*legacyDir*/, bool>                          CleanLegacyCodexSkills,
            Func<string /*agentJsonPath*/, SettingsEdit>?             InstallKiroHooks = null,
            Func<string /*extensionPath*/, SettingsEdit>?             InstallPiExtension = null,
            Func<string /*pluginPath*/, SettingsEdit>?                InstallOpenCodeExtension = null,
            Func<CodexConfigToml.Change>?                            EnableCodexNetworkAccess = null,
            Func<CodexConfigToml.Change>?                            RegisterCodexMcp = null,
            Func<string /*hooksPath*/, SettingsEdit>?                InstallAntigravityHooks = null,
            Func<JsonMcpConfigWriter.Change>?                        RegisterCursorMcp = null,
            Func<JsonMcpConfigWriter.Change>?                        RegisterCopilotMcp = null,
            Func<AgentInstructionsWriter.Change>?                    InstallCopilotInstructions = null,
            Func<string /*skillsDir*/, bool>?                        AgentSkillsCurrent = null,
            Func<JsonMcpConfigWriter.Change>?                        RegisterGeminiMcp = null,
            Func<AgentInstructionsWriter.Change>?                    InstallGeminiInstructions = null,
            Func<JsonMcpConfigWriter.Change>?                        RegisterAntigravityMcp = null,
            Func<AgentInstructionsWriter.Change>?                    InstallAntigravityInstructions = null,
            Func<JsonMcpConfigWriter.Change>?                        RegisterOpenCodeMcp = null,
            Func<AgentInstructionsWriter.Change>?                    InstallOpenCodeInstructions = null,
            Func<JsonMcpConfigWriter.Change>?                        RegisterKiroMcp = null,
            Func<string /*mcpExtensionPath*/, SettingsEdit>?         InstallPiMcp = null,
            Func<AgentInstructionsWriter.Change>?                    InstallPiInstructions = null,
            Func<KiroCrewHookInstaller.Outcome>?                     InstallKiroCrewHook = null,
            Func<string /*hooksTomlPath*/, SettingsEdit>?            InstallVibeHooks = null,
            Func<TomlConfigFile.Outcome>?                           RegisterVibeMcp = null,
            Func<string /*hooksJsonPath*/, SettingsEdit>?            InstallGrokHooks = null,
            Func<string /*settingsPath*/, SettingsEdit>?             InstallMuseHooks = null,
            Func<bool>?                                              CopilotHooksNeedPath = null,
            Func<JsonMcpConfigWriter.Change>?                        RegisterMuseMcp = null,
            Func<string /*skillsDir*/, IReadOnlySet<string>>?        ReadAgentSkillsConsumers = null,
            Func<SettingsEdit>?                                      EnableCopilotToolSearch = null,
            Action<string /*skillsDir*/, IEnumerable<string>>?       WriteAgentSkillsConsumers = null,
            Func<TomlConfigFile.Outcome>?                            RegisterGrokMcp = null,
            Func<string?>?                                           OpenCodeVersion = null
        );

    internal record Result(
            bool ClaudeInstalled,
            bool CodexHooksInstalled,
            bool AgentSkillsInstalled,
            bool CursorHooksInstalled,
            bool CopilotHooksInstalled,
            bool GeminiHooksInstalled = false,
            bool KiroHooksInstalled = false,
            bool PiExtensionInstalled = false,
            bool OpenCodeExtensionInstalled = false,
            bool CodexNetworkAccessApplied = false,
            bool CodexMcpRegistered = false,
            bool AntigravityHooksInstalled = false,
            bool CursorMcpRegistered = false,
            bool CopilotMcpRegistered = false,
            bool CopilotInstructionsInstalled = false,
            bool GeminiMcpRegistered = false,
            bool GeminiInstructionsInstalled = false,
            bool AntigravityMcpRegistered = false,
            bool AntigravityInstructionsInstalled = false,
            bool AntigravitySkillsInstalled = false,
            bool OpenCodeMcpRegistered = false,
            bool OpenCodeInstructionsInstalled = false,
            bool KiroMcpRegistered = false,
            bool KiroSkillsInstalled = false,
            bool PiMcpInstalled = false,
            bool PiInstructionsInstalled = false,
            bool KiroCrewHookInstalled = false,
            bool KiroCrewSkillsInstalled = false,
            bool VibeHooksInstalled = false,
            bool VibeMcpRegistered = false,
            bool GrokHooksInstalled = false,
            bool MuseHooksInstalled = false,
            bool CopilotToolSearchEnabled = false,
            bool GrokMcpRegistered = false,
            bool MuseMcpRegistered = false
        ) {
        /// <summary>Files an installer found already current. Their harness still counts as installed; the files are
        /// left out of <see cref="InstalledPaths"/>, which lists only what this run wrote.</summary>
        internal IReadOnlySet<string> UnchangedPaths { get; init; } = FrozenSet<string>.Empty;

        /// <summary>
        /// True when at least one agent's hooks were installed — i.e. there's a
        /// session that will start streaming on the agent's next launch. Skills-only
        /// installs don't count: skills add recall/commands, not the SessionStart hook
        /// that records transcripts. Co-located with the record so the set stays in sync
        /// as agents are added (consumers like SetupCommand's restart tip key off this).
        /// </summary>
        internal bool AnyHooksInstalled =>
            ClaudeInstalled || CodexHooksInstalled || CursorHooksInstalled || CopilotHooksInstalled || GeminiHooksInstalled || KiroHooksInstalled || KiroCrewHookInstalled || PiExtensionInstalled || OpenCodeExtensionInstalled || AntigravityHooksInstalled || VibeHooksInstalled || GrokHooksInstalled || MuseHooksInstalled;
    }

    /// <summary>
    /// Every file or directory this run put kcap into, without repeats. Read off the result rather than
    /// collected by the installers, so a path appears only for a write the step reports as done; an
    /// installer that writes a second file needs that file added here too.
    /// </summary>
    internal static IReadOnlyList<string> InstalledPaths(Result r, Paths p) {
        var paths = new List<string>();

        void Add(bool done, string path) {
            if (done && !string.IsNullOrEmpty(path) && !paths.Contains(path)) paths.Add(path);
        }

        bool Wrote(bool installed, string path) => installed && !r.UnchangedPaths.Contains(path);

        Add(Wrote(r.ClaudeInstalled, p.ClaudeSettingsPath), p.ClaudeSettingsPath);
        Add(Wrote(r.CodexHooksInstalled, p.CodexHooksPath), p.CodexHooksPath);
        Add(r.CodexNetworkAccessApplied || r.CodexMcpRegistered, p.CodexConfigTomlPath);
        Add(r.AgentSkillsInstalled, p.AgentsSkillsDir);
        Add(Wrote(r.CursorHooksInstalled, p.CursorHooksPath), p.CursorHooksPath);
        Add(r.CursorMcpRegistered, p.CursorMcpPath);
        Add(Wrote(r.CopilotHooksInstalled, p.CopilotHooksPath), p.CopilotHooksPath);
        Add(r.CopilotMcpRegistered, p.CopilotMcpPath);
        Add(r.CopilotInstructionsInstalled, p.CopilotInstructionsPath);
        Add(r.CopilotToolSearchEnabled, p.CopilotSettingsPath);
        Add(Wrote(r.GeminiHooksInstalled, p.GeminiSettingsPath) || r.GeminiMcpRegistered, p.GeminiSettingsPath);
        Add(r.GeminiInstructionsInstalled, p.GeminiInstructionsPath);
        Add(Wrote(r.KiroHooksInstalled, p.KiroHooksPath), p.KiroHooksPath);
        if (Wrote(r.KiroHooksInstalled, p.KiroHooksPath) && p.KiroHooksPath.Length > 0)
            Add(true, PluginCommand.KiroSettingsPathFor(p.KiroHooksPath));
        Add(r.KiroMcpRegistered, p.KiroMcpPath);
        Add(r.KiroSkillsInstalled, p.KiroSkillsDir);
        Add(Wrote(r.KiroCrewHookInstalled, p.KiroCrewHookScript), p.KiroCrewHookScript);
        Add(r.KiroCrewSkillsInstalled, p.KiroCrewSkillsDir);
        Add(Wrote(r.PiExtensionInstalled, p.PiExtensionPath), p.PiExtensionPath);
        Add(Wrote(r.PiMcpInstalled, p.PiMcpExtensionPath), p.PiMcpExtensionPath);
        Add(r.PiInstructionsInstalled, p.PiAgentsMdPath);
        Add(Wrote(r.OpenCodeExtensionInstalled, p.OpenCodeExtensionPath), p.OpenCodeExtensionPath);
        Add(r.OpenCodeMcpRegistered, p.OpenCodeMcpPath);
        Add(r.OpenCodeInstructionsInstalled, p.OpenCodeInstructionsPath);
        Add(Wrote(r.AntigravityHooksInstalled, p.AntigravityHooksPath), p.AntigravityHooksPath);
        if (Wrote(r.AntigravityHooksInstalled, p.AntigravityHooksPath) && Path.GetDirectoryName(p.AntigravityHooksPath) is { Length: > 0 } agyDir)
            Add(true, Path.Combine(agyDir, AntigravityHooksInstaller.PluginManifestFileName));
        Add(r.AntigravityMcpRegistered, p.AntigravityMcpPath);
        Add(r.AntigravityInstructionsInstalled, p.AntigravityInstructionsPath);
        Add(r.AntigravitySkillsInstalled, p.AntigravitySkillsDir);
        Add(Wrote(r.VibeHooksInstalled, p.VibeHooksPath), p.VibeHooksPath);
        Add(r.VibeMcpRegistered, p.VibeConfigPath);
        Add(Wrote(r.GrokHooksInstalled, p.GrokHooksPath), p.GrokHooksPath);
        Add(r.GrokMcpRegistered, p.GrokConfigPath);
        Add(Wrote(r.MuseHooksInstalled, p.MuseSettingsPath) || r.MuseMcpRegistered, p.MuseSettingsPath);

        return paths;
    }

    /// <summary>
    /// Drives the agent-detection branches and dispatches to the installer
    /// delegates. Subsequent tasks fill in Claude, Codex hooks, Codex skills,
    /// Cursor hooks, and neither-detected behaviour.
    /// </summary>
    internal static Task<Result> RunAsync(
            Options            options,
            DetectedAgents     detected,
            Paths              paths,
            Installers         installers,
            Func<string, bool> prompt,
            Action<string>     writeLine
        ) {
        // Ordered early-returns — BEFORE any Handle*/HandleAgentSkills/selected work — so a
        // decline (or a no-agents machine) guarantees zero artifact mutations. See
        // SetupDecisions.DecideInstallAgents for how SetupCommand derives InstallAgents.
        if (detected is { Claude: false, Codex: false, Cursor: false, Copilot: false, Gemini: false, Kiro: false, Pi: false, OpenCode: false, Antigravity: false, Vibe: false, Grok: false, Muse: false }) {
            writeLine("  [yellow]⚠ No supported agent CLI detected.[/] Install Claude Code, Codex CLI, Cursor, Copilot CLI, Gemini CLI, Kiro CLI, Pi, OpenCode, Antigravity, Mistral Vibe, Grok Build, or Muse Code to start storing sessions.");
            writeLine("  [dim]· For Copilot in VS Code, open VS Code once and run setup again.[/]");

            return Task.FromResult(new Result(false, false, false, false, false));
        }

        if (!options.InstallAgents) {
            writeLine("  [dim]· Skipping coding-agent setup[/]");

            return Task.FromResult(new Result(false, false, false, false, false));
        }

        var unchanged = new HashSet<string>(StringComparer.Ordinal);
        installers = Tracking(installers, unchanged, paths);

        var claudeInstalled       = HandleClaude(options, detected, paths, installers, writeLine);
        var codexHooksInstalled   = HandleCodexHooks(options, detected, paths, installers, writeLine);
        var codexNetworkApplied   = HandleCodexNetworkAccess(options, paths, installers, prompt, writeLine, codexHooksInstalled);
        var codexMcpRegistered    = HandleCodexMcp(paths, installers, writeLine, codexHooksInstalled);
        // Every MCP registration below is gated on toolsEligible rather than on the hooks having
        // installed. They are separate decisions — declining capture is not declining the tools — and
        // the hooks result cannot tell "the user skipped it" from "we could not install it".
        var cursorHooksInstalled  = HandleCursorHooks(options, detected, paths, installers, writeLine, out var cursorTools);
        var cursorMcpRegistered   = HandleCursorMcp(options, paths, installers, writeLine, cursorTools);
        var copilotHooksInstalled = HandleCopilotHooks(options, detected, paths, installers, writeLine, out var copilotTools);
        var copilotMcpRegistered  = HandleCopilotMcp(options, paths, installers, writeLine, copilotTools);
        var copilotInstructionsInstalled = HandleCopilotInstructions(options, paths, installers, writeLine, copilotHooksInstalled);
        var copilotToolSearchEnabled = HandleCopilotToolSearch(options, paths, installers, writeLine, copilotTools);
        var geminiHooksInstalled  = HandleGeminiHooks(options, detected, paths, installers, writeLine, out var geminiSelected, out var geminiTools);
        var geminiMcpRegistered   = HandleGeminiMcp(options, paths, installers, writeLine, geminiTools);
        // Instructions live in the independent ~/.gemini/GEMINI.md — gate them on the user having
        // SELECTED Gemini (not on hook-write success), so a malformed settings.json that fails the
        // shared hooks/MCP write doesn't also block healing GEMINI.md.
        var geminiInstructionsInstalled = HandleGeminiInstructions(options, paths, installers, writeLine, geminiSelected);
        var kiroHooksInstalled    = HandleKiroHooks(options, detected, paths, installers, writeLine, out var kiroSelected);
        var kiroMcpRegistered     = HandleKiroMcp(options, paths, installers, writeLine, kiroSelected);
        // Kiro's skills live in ~/.kiro/skills (Kiro doesn't read ~/.agents/skills) and steer it toward
        // the kcap MCP tools — gate on the user having SELECTED Kiro, like the MCP registration.
        var kiroSkillsInstalled   = HandleKiroSkills(options, paths, installers, writeLine, kiroSelected);
        var kiroCrewHookInstalled = HandleKiroCrewHook(options, paths, installers, writeLine, kiroSelected);
        var kiroCrewSkillsInstalled = HandleKiroCrewSkills(options, paths, installers, writeLine, kiroSelected);
        var piExtensionInstalled  = HandlePiExtension(options, detected, paths, installers, writeLine, out var piSelected, out var piTools);
        // Pi has no JSON MCP config: the "MCP" is a second extension file (kcap-mcp.ts) and the
        // instructions live in the independent ~/.pi/agent/AGENTS.md — gate both on the user having
        // SELECTED Pi (not on the ingest-write result) so a failed ingest write doesn't block them.
        var piMcpInstalled        = HandlePiMcp(options, paths, installers, writeLine, piTools);
        var piInstructionsInstalled = HandlePiInstructions(options, paths, installers, writeLine, piSelected);
        var openCodeExtensionInstalled = HandleOpenCodeExtension(options, detected, paths, installers, writeLine, out var openCodeTools);
        var openCodeMcpRegistered      = HandleOpenCodeMcp(options, paths, installers, writeLine, openCodeTools);
        var openCodeInstructionsInstalled = HandleOpenCodeInstructions(options, paths, installers, writeLine, openCodeExtensionInstalled);
        var antigravityHooksInstalled  = HandleAntigravityHooks(options, detected, paths, installers, writeLine, out var antigravitySelected, out var antigravityTools);
        // Antigravity's MCP (own mcp_config.json), instructions (shared GEMINI.md) and skills
        // (~/.gemini/skills) live in files SEPARATE from its hooks.json, so gate them on the user
        // having SELECTED Antigravity (opted-in + kcap on PATH), not on the hook-write succeeding.
        var antigravityMcpRegistered   = HandleAntigravityMcp(options, paths, installers, writeLine, antigravityTools);
        var antigravityInstructionsInstalled = HandleAntigravityInstructions(options, paths, installers, writeLine, antigravitySelected);
        var antigravitySkillsInstalled = HandleAntigravitySkills(options, paths, installers, writeLine, antigravitySelected);
        var vibeHooksInstalled    = HandleVibeHooks(options, detected, paths, installers, writeLine, out var vibeTools);
        var vibeMcpRegistered     = HandleVibeMcp(options, paths, installers, writeLine, vibeTools);
        var grokHooksInstalled    = HandleGrokHooks(options, detected, paths, installers, writeLine);
        var grokMcpRegistered      = HandleGrokMcp(options, detected, paths, installers, writeLine);
        var museHooksInstalled    = HandleMuseHooks(options, detected, paths, installers, writeLine, out var museTools);
        var museMcpRegistered     = HandleMuseMcp(options, paths, installers, writeLine, museTools);

        // the shared ~/.agents/skills/ install is decoupled from Codex: run it
        // once when any non-Claude agent is detected, independent of that agent's hook
        // install. Placed last so it follows the per-agent steps.
        //
        // Its audience is the vendors the caller actually asked for, which on the terminal path is
        // every detected one — the single yes/no prompt names skills, so a yes covers them. The
        // browser asked per vendor and never mentions skills, so a vendor declined there is not an
        // audience for a tree only it would read, and the legacy Codex sweep behind this must not run
        // for a Codex the user turned down.
        var skillsAudience = SkillsAudience(options, detected);

        var agentSkillsInstalled  = HandleAgentSkills(skillsAudience, detected, paths, installers, writeLine);

        return Task.FromResult(
            new Result(
                claudeInstalled,
                codexHooksInstalled,
                agentSkillsInstalled,
                cursorHooksInstalled,
                copilotHooksInstalled,
                geminiHooksInstalled,
                kiroHooksInstalled,
                piExtensionInstalled,
                openCodeExtensionInstalled,
                codexNetworkApplied,
                codexMcpRegistered,
                antigravityHooksInstalled,
                CursorMcpRegistered: cursorMcpRegistered,
                CopilotMcpRegistered: copilotMcpRegistered,
                CopilotInstructionsInstalled: copilotInstructionsInstalled,
                CopilotToolSearchEnabled: copilotToolSearchEnabled,
                GeminiMcpRegistered: geminiMcpRegistered,
                GeminiInstructionsInstalled: geminiInstructionsInstalled,
                AntigravityMcpRegistered: antigravityMcpRegistered,
                AntigravityInstructionsInstalled: antigravityInstructionsInstalled,
                AntigravitySkillsInstalled: antigravitySkillsInstalled,
                OpenCodeMcpRegistered: openCodeMcpRegistered,
                OpenCodeInstructionsInstalled: openCodeInstructionsInstalled,
                KiroMcpRegistered: kiroMcpRegistered,
                KiroSkillsInstalled: kiroSkillsInstalled,
                PiMcpInstalled: piMcpInstalled,
                PiInstructionsInstalled: piInstructionsInstalled,
                KiroCrewHookInstalled: kiroCrewHookInstalled,
                KiroCrewSkillsInstalled: kiroCrewSkillsInstalled,
                VibeHooksInstalled: vibeHooksInstalled,
                VibeMcpRegistered: vibeMcpRegistered,
                GrokHooksInstalled: grokHooksInstalled,
                GrokMcpRegistered: grokMcpRegistered,
                MuseHooksInstalled: museHooksInstalled,
                MuseMcpRegistered: museMcpRegistered
            ) { UnchangedPaths = unchanged }
        );
    }

    /// <summary>Notes the path of every install that found its file already current.</summary>
    static Installers Tracking(Installers i, ISet<string> unchanged, Paths paths) {
        SettingsEdit Note(SettingsEdit edit, string path) {
            if (edit == SettingsEdit.Unchanged) unchanged.Add(path);

            return edit;
        }

        Func<string, SettingsEdit>? Wrap(Func<string, SettingsEdit>? install) =>
            install is null ? null : path => Note(install(path), path);

        return i with {
            InstallClaudePlugin      = (settings, plugin) => Note(i.InstallClaudePlugin(settings, plugin), settings),
            InstallCodexHooks        = Wrap(i.InstallCodexHooks)!,
            InstallCursorHooks       = Wrap(i.InstallCursorHooks)!,
            InstallCopilotHooks      = Wrap(i.InstallCopilotHooks)!,
            InstallGeminiHooks       = Wrap(i.InstallGeminiHooks)!,
            InstallKiroHooks         = Wrap(i.InstallKiroHooks),
            InstallKiroCrewHook      = i.InstallKiroCrewHook is not { } installCrew ? null : () => {
                var outcome = installCrew();
                if (outcome == KiroCrewHookInstaller.Outcome.Unchanged) unchanged.Add(paths.KiroCrewHookScript);

                return outcome;
            },
            InstallPiExtension       = Wrap(i.InstallPiExtension),
            InstallOpenCodeExtension = Wrap(i.InstallOpenCodeExtension),
            InstallAntigravityHooks  = Wrap(i.InstallAntigravityHooks),
            InstallPiMcp             = Wrap(i.InstallPiMcp),
            InstallVibeHooks         = Wrap(i.InstallVibeHooks),
            InstallGrokHooks         = Wrap(i.InstallGrokHooks),
            InstallMuseHooks         = Wrap(i.InstallMuseHooks),
        };
    }

    static bool Installed(SettingsEdit edit) => edit is SettingsEdit.Changed or SettingsEdit.Unchanged;

    static string AlreadyInstalledLine(string what) => $"  [dim]· {what} already installed — no change needed[/]";

    /// <summary>Names only what the skip flags leave to install, so the line never promises a skipped part.</summary>
    internal static string KiroCliMissingLine(bool skipMcp, bool skipSkills, bool hasCrew) =>
        hasCrew
            ? "kiro-cli is not on PATH, so Kiro CLI sessions are not stored. If you install it later, run: kcap plugin install --kiro."
            : "kiro-cli is not on PATH, so kcap cannot make its agent your default: Kiro CLI sessions are not stored."
      + (skipMcp, skipSkills) switch {
            (false, false) => " MCP servers and skills are still installed.",
            (false, true)  => " MCP servers are still installed.",
            (true, false)  => " Skills are still installed.",
            _              => "",
        };

    static bool HandleKiroHooks(
            Options            options,
            DetectedAgents     detected,
            Paths              paths,
            Installers         installers,
            Action<string>     writeLine,
            out bool           selected
        ) {
        selected = false;

        if (!detected.Kiro) {
            writeLine("  [dim]· Kiro CLI not detected — skipping[/]");

            return false;
        }

        writeLine(detected.KiroCli ? "  [green]✓[/] Kiro CLI detected" : "  [green]✓[/] Kiro detected");

        // Both flags → nothing will be written (no agent clone, no MCP), so short-circuit with the
        // accurate message BEFORE the PATH precheck — that check only matters when we'd write a
        // config that invokes `kcap`.
        if (options is { SkipKiro: true, SkipKiroMcp: true }) {
            writeLine("  [dim]· Kiro CLI skipped by flags (hooks + MCP)[/]");

            return false;
        }

        // kcap must be on PATH for BOTH the agent hooks (`kcap hook`) and the MCP servers (`kcap mcp`) —
        // same precheck as the Cursor/Copilot branches. No kcap → neither hooks nor MCP.
        if (!installers.CapacitorOnPath()) {
            writeLine("  [yellow]⚠[/] Kiro integration skipped — 'kcap' is not on PATH.");
            writeLine("    [dim]" + Markup.Escape(InstallProvenance.NotOnPathHint()) + "[/]");

            return false;
        }

        // --skip-kiro-hooks (alone) opts out of ONLY the invasive agent clone + default-agent flip. The
        // independent, non-invasive MCP registration (~/.kiro/settings/mcp.json) still applies —
        // gated separately by --skip-kiro-mcp — so MCP stays eligible under --skip-kiro-hooks.
        if (options.SkipKiro) {
            writeLine("  [dim]· Kiro CLI hooks skipped by flag — MCP still registered (use --skip-kiro-mcp to skip that too)[/]");
            selected = true;   // MCP eligibility; HandleKiroMcp still honours --skip-kiro-mcp

            return false;
        }

        // Opted into Kiro (InstallAgents true, not skipped) + kcap on PATH → hooks + MCP. MCP still
        // registers even if the clone below fails.
        selected = true;

        // An agent already cloned needs no kiro-cli to refresh.
        if (!detected.KiroCli && !File.Exists(paths.KiroHooksPath)) {
            writeLine($"  [dim]· {Markup.Escape(KiroCliMissingLine(options.SkipKiroMcp, options.SkipKiroSkills, hasCrew: installers.InstallKiroCrewHook is not null))}[/]");

            return false;
        }

        var edit = installers.InstallKiroHooks?.Invoke(paths.KiroHooksPath) ?? SettingsEdit.Failed;

        if (!Installed(edit)) {
            writeLine($"  [yellow]⚠[/] Could not set up the Kiro agent hooks, so kiro-cli sessions are not stored. {Markup.Escape(PluginCommand.KiroSignInHint)}");

            return false;
        }

        if (edit == SettingsEdit.Unchanged) {
            writeLine(AlreadyInstalledLine("Kiro hooks"));
        } else {
            writeLine($"  [green]✓[/] Kiro hooks installed ({Markup.Escape(paths.KiroHooksPath)})");
            writeLine("  [dim]  Note: Kiro loads agent hooks at startup — restart any running kiro session to pick them up.[/]");
        }

        return true;
    }

    /// <summary>Registers the kcap MCP servers in <c>~/.kiro/settings/mcp.json</c>, gated on
    /// <paramref name="kiroSelected"/> (independent of the agent-clone outcome) + <see cref="Options.SkipKiroMcp"/>.</summary>
    static bool HandleKiroMcp(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           kiroSelected
        ) {
        if (installers.RegisterKiroMcp is null || !kiroSelected || options.SkipKiroMcp) return false;

        var configPath = Markup.Escape(paths.KiroMcpPath);

        switch (installers.RegisterKiroMcp()) {
            case JsonMcpConfigWriter.Change.Updated:
                writeLine($"  [green]✓[/] Kiro MCP servers registered ([dim]{configPath}[/])");

                return true;
            case JsonMcpConfigWriter.Change.Unchanged:
                writeLine("  [dim]· Kiro MCP servers already registered — no change needed[/]");

                return false;
            default:
                writeLine($"  [yellow]⚠[/] Could not register Kiro MCP servers in {configPath} — see README to add them manually.");

                return false;
        }
    }

    /// <summary>
    /// Installs kcap's Kiro Crew hook script when Crew is present (the installer is null otherwise).
    /// Crew regenerates its agent profiles and keeps only scripts from <c>~/.kiro/hooks</c>, so
    /// kcap.json's hook never reaches a Crew session. Honours <c>--skip-kiro-hooks</c>, which declines
    /// capture.
    /// </summary>
    static bool HandleKiroCrewHook(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           kiroSelected
        ) {
        if (installers.InstallKiroCrewHook is null || !kiroSelected || options.SkipKiro) return false;

        var script = Markup.Escape(paths.KiroCrewHookScript);

        switch (installers.InstallKiroCrewHook()) {
            case KiroCrewHookInstaller.Outcome.Written:
                writeLine($"  [green]✓[/] Kiro Crew hook installed ([dim]{script}[/])");
                writeLine("  [dim]  Note: restart Kiro Crew so its agents pick it up.[/]");

                return true;
            case KiroCrewHookInstaller.Outcome.Unchanged:
                writeLine("  [dim]· Kiro Crew hook already installed — no change needed[/]");

                return true;
            case KiroCrewHookInstaller.Outcome.Unowned:
                writeLine($"  [yellow]⚠[/] {script} exists and was not written by kcap — left alone, so Kiro Crew sessions are not recorded.");

                return false;
            default:
                writeLine($"  [yellow]⚠[/] Could not write the Kiro Crew hook to {script}.");

                return false;
        }
    }

    /// <summary>Installs kcap's skills into Kiro Crew's own skills root, which is all Crew reads.</summary>
    static bool HandleKiroCrewSkills(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           kiroSelected
        ) {
        if (string.IsNullOrEmpty(paths.KiroCrewSkillsDir) || !kiroSelected || options.SkipKiroSkills) return false;

        var dst = paths.KiroCrewSkillsDir;

        if (installers.AgentSkillsCurrent?.Invoke(dst) == true) {
            writeLine("  [dim]· Kiro Crew skills already up to date — no change needed[/]");

            return false;
        }

        if (paths.PluginDir is null) {
            writeLine("  [yellow]⚠[/] Kiro Crew skills could not be installed (plugin directory not found).");

            return false;
        }

        if (installers.InstallAgentSkills(Path.Combine(paths.PluginDir, "skills"), dst) is { } failure) {
            SkillsCopyFailed("Kiro Crew skills", dst, failure, writeLine);

            return false;
        }

        writeLine($"  [green]✓[/] Kiro Crew skills installed ([dim]{Markup.Escape(dst)}[/])");

        return true;
    }

    /// <summary>
    /// Installs kcap's skills into <c>~/.kiro/skills</c> (Kiro reads these via the agent's
    /// <c>skill:///~/.kiro/skills/*/SKILL.md</c> resources — NOT the agent-agnostic
    /// <c>~/.agents/skills</c>), steering Kiro toward the kcap MCP tools. Gated on the user having
    /// SELECTED Kiro (same trigger as <see cref="HandleKiroMcp"/>) and on <see cref="Options.SkipKiroSkills"/>.
    /// Mirrors <see cref="HandleAntigravitySkills"/>.
    /// </summary>
    static bool HandleKiroSkills(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           kiroSelected
        ) {
        if (!kiroSelected || options.SkipKiroSkills) return false;

        var dst = paths.KiroSkillsDir;

        if (installers.AgentSkillsCurrent?.Invoke(dst) == true) {
            writeLine("  [dim]· Kiro skills already up to date — no change needed[/]");

            return false;
        }

        if (paths.PluginDir is null) {
            writeLine("  [yellow]⚠[/] Kiro skills could not be installed (plugin directory not found).");

            return false;
        }

        var src = Path.Combine(paths.PluginDir, "skills");

        if (installers.InstallAgentSkills(src, dst) is { } failure) {
            SkillsCopyFailed("Kiro skills", dst, failure, writeLine);

            return false;
        }

        writeLine($"  [green]✓[/] Kiro skills installed ([dim]{Markup.Escape(dst)}[/])");

        return true;
    }

    static bool HandleCopilotHooks(
            Options            options,
            DetectedAgents     detected,
            Paths              paths,
            Installers         installers,
            Action<string>     writeLine,
            out bool           toolsEligible
        ) {
        // Independent of the hooks — see HandleCursorHooks.
        toolsEligible = false;

        if (!detected.Copilot) {
            writeLine("  [dim]· Copilot not detected — skipping. For Copilot in VS Code, open VS Code once and run setup again[/]");

            return false;
        }

        writeLine(detected.CopilotHostApp is { } host
            ? $"  [green]✓[/] Copilot detected in {Markup.Escape(host)}"
            : "  [green]✓[/] Copilot detected");

        if (options.SkipCopilot && (options.SkipCopilotMcp || !options.ToolsIndependentOfCapture)) {
            writeLine("  [dim]· Copilot CLI hooks skipped by flag[/]");

            return false;
        }

        // Only a bare command relies on Copilot finding kcap on PATH.
        if ((installers.CopilotHooksNeedPath?.Invoke() ?? true) && !installers.CapacitorOnPath()) {
            writeLine("  [yellow]⚠[/] Copilot hooks not installed — 'kcap' is not on PATH.");
            writeLine("    [dim]" + Markup.Escape(InstallProvenance.NotOnPathHint()) + "[/]");

            return false;
        }

        // kcap.json and mcp-config.json are separate files — see HandleCursorHooks.
        toolsEligible = true;

        if (options.SkipCopilot) {
            writeLine("  [dim]· Copilot CLI capture declined — registering the MCP servers only[/]");

            return false;
        }

        var edit = installers.InstallCopilotHooks(paths.CopilotHooksPath);

        if (!Installed(edit)) {
            writeLine("  [yellow]⚠[/] Could not write Copilot hooks file.");

            return false;
        }

        if (edit == SettingsEdit.Unchanged) {
            writeLine(AlreadyInstalledLine("Copilot hooks"));
        } else {
            writeLine($"  [green]✓[/] Copilot hooks installed ({Markup.Escape(paths.CopilotHooksPath)})");
            writeLine(CopilotHooksNote);
        }

        return true;
    }

    /// VS Code runs new hooks without a restart; a Copilot CLI session in a terminal loads them at startup.
    internal const string CopilotHooksNote =
        "  [dim]  Note: chats in VS Code are stored now. Restart any copilot session running in a terminal to pick up the hooks[/]";

    /// VS Code loads kcap's MCP servers only when it starts.
    internal const string CopilotMcpNote = "  [dim]  Note: quit and reopen VS Code to give Copilot kcap's tools[/]";

    static bool HandleGeminiHooks(
            Options            options,
            DetectedAgents     detected,
            Paths              paths,
            Installers         installers,
            Action<string>     writeLine,
            out bool           selected,
            out bool           toolsEligible
        ) {
        // `selected` = the user opted into Gemini (detected + not skipped, InstallAgents true) AND
        // kcap is on PATH — i.e. a full Gemini integration was requested. It stays true even when the
        // hook WRITE fails (malformed shared settings.json), so the independent ~/.gemini/GEMINI.md can
        // still be healed; the bool return still reflects only actual hook-write success.
        //
        // `toolsEligible` is deliberately WIDER: it survives --skip-gemini-hooks, because declining
        // capture is not declining the MCP servers. See HandleCursorHooks.
        selected      = false;
        toolsEligible = false;

        if (!detected.Gemini) {
            writeLine("  [dim]· Gemini CLI not detected — skipping[/]");

            return false;
        }

        writeLine("  [green]✓[/] Gemini CLI detected");

        if (options.SkipGemini && (options.SkipGeminiMcp || !options.ToolsIndependentOfCapture)) {
            writeLine("  [dim]· Gemini CLI hooks skipped by flag[/]");

            return false;
        }

        // settings.json writes the bare "kcap hook --gemini" command and relies
        // on Gemini finding it on PATH — same precheck as the Cursor/Copilot branch.
        if (!installers.CapacitorOnPath()) {
            writeLine("  [yellow]⚠[/] Gemini hooks not installed — 'kcap' is not on PATH.");
            writeLine("    [dim]" + Markup.Escape(InstallProvenance.NotOnPathHint()) + "[/]");

            return false;
        }

        // Only reachable with ToolsIndependentOfCapture: the flag-only opt-out returned above.
        if (options.SkipGemini) {
            // Skipped, not failed: declining capture says nothing about the MCP servers.
            toolsEligible = true;

            writeLine("  [dim]· Gemini CLI capture declined — registering the MCP servers only[/]");

            return false;
        }

        selected = true;  // opted in + kcap on PATH → GEMINI.md may install even if the hook write fails

        var edit = installers.InstallGeminiHooks(paths.GeminiSettingsPath);

        if (!Installed(edit)) {
            writeLine("  [yellow]⚠[/] Could not install Gemini hooks — ensure settings.json is valid JSON (left untouched).");

            return false;
        }

        // Only AFTER the write succeeds, and Gemini is the one vendor where that is right: its hooks
        // and its MCP servers live in the SAME settings.json, so a write that failed is real evidence
        // the MCP write would fail too. Everywhere else the two are separate files.
        toolsEligible = true;

        if (edit == SettingsEdit.Unchanged) {
            writeLine(AlreadyInstalledLine("Gemini hooks"));
        } else {
            writeLine($"  [green]✓[/] Gemini hooks installed ({Markup.Escape(paths.GeminiSettingsPath)})");
            writeLine("  [dim]  Note: Gemini loads hook config at startup — restart any running gemini session to pick them up.[/]");
        }

        return true;
    }

    static bool HandleVibeHooks(
            Options            options,
            DetectedAgents     detected,
            Paths              paths,
            Installers         installers,
            Action<string>     writeLine,
            out bool           toolsEligible
        ) {
        toolsEligible = false;

        if (!detected.Vibe) {
            writeLine("  [dim]· Mistral Vibe not detected — skipping[/]");

            return false;
        }

        writeLine("  [green]✓[/] Mistral Vibe detected");

        if (options.SkipMistralVibe && (options.SkipMistralVibeMcp || !options.ToolsIndependentOfCapture)) {
            writeLine("  [dim]· Mistral Vibe hooks skipped by flag[/]");

            return false;
        }

        // hooks.toml writes the bare "kcap hook --mistral-vibe" command and relies on Vibe finding it on PATH.
        if (!installers.CapacitorOnPath()) {
            writeLine("  [yellow]⚠[/] Vibe hooks not installed — 'kcap' is not on PATH.");
            writeLine("    [dim]" + Markup.Escape(InstallProvenance.NotOnPathHint()) + "[/]");

            return false;
        }

        // Vibe's hooks.toml and config.toml are SEPARATE files, so the MCP servers stay eligible even
        // when the hook write fails — unlike Gemini, where both share settings.json.
        toolsEligible = true;

        // Only reachable with ToolsIndependentOfCapture: the flag-only opt-out returned above.
        if (options.SkipMistralVibe) {
            writeLine("  [dim]· Mistral Vibe capture declined — registering the MCP servers only[/]");

            return false;
        }

        var edit = installers.InstallVibeHooks?.Invoke(paths.VibeHooksPath) ?? SettingsEdit.Failed;

        if (!Installed(edit)) {
            writeLine("  [yellow]⚠[/] Could not install Vibe hooks — ensure hooks.toml is valid TOML (left untouched).");

            return false;
        }

        if (edit == SettingsEdit.Unchanged) {
            writeLine(AlreadyInstalledLine("Vibe hooks"));
        } else {
            writeLine($"  [green]✓[/] Vibe hooks installed ({Markup.Escape(paths.VibeHooksPath)})");
            writeLine("  [dim]  Note: Vibe loads hook config at startup — restart any running vibe session to pick them up.[/]");
        }

        return true;
    }

    static bool HandleGrokHooks(
            Options            options,
            DetectedAgents     detected,
            Paths              paths,
            Installers         installers,
            Action<string>     writeLine
        ) {
        if (!detected.Grok) {
            writeLine("  [dim]· Grok Build not detected — skipping[/]");

            return false;
        }

        writeLine("  [green]✓[/] Grok Build detected");

        if (options.SkipGrok) {
            writeLine(options.ToolsIndependentOfCapture && !options.SkipGrokMcp
                ? "  [dim]· Grok Build capture declined — registering the MCP servers only[/]"
                : "  [dim]· Grok Build hooks skipped[/]");

            return false;
        }

        // The hook file names the bare "kcap hook --grok" command, so Grok must find kcap on PATH.
        if (!installers.CapacitorOnPath()) {
            writeLine("  [yellow]⚠[/] Grok Build hooks not installed — 'kcap' is not on PATH.");
            writeLine("    [dim]" + Markup.Escape(InstallProvenance.NotOnPathHint()) + "[/]");

            return false;
        }

        var edit = installers.InstallGrokHooks?.Invoke(paths.GrokHooksPath) ?? SettingsEdit.Failed;

        if (!Installed(edit)) {
            writeLine($"  [yellow]⚠[/] Could not write Grok Build hooks to {Markup.Escape(paths.GrokHooksPath)}.");

            return false;
        }

        if (edit == SettingsEdit.Unchanged) {
            writeLine(AlreadyInstalledLine("Grok Build hooks"));
        } else {
            writeLine($"  [green]✓[/] Grok Build hooks installed ({Markup.Escape(paths.GrokHooksPath)})");
            writeLine("  [dim]  Note: Grok Build loads hooks at startup — restart any running Grok Build session to pick them up.[/]");
        }

        return true;
    }

    static bool HandleVibeMcp(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           vibeToolsEligible
        ) {
        if (installers.RegisterVibeMcp is null || !vibeToolsEligible || options.SkipMistralVibeMcp) return false;

        var configPath = Markup.Escape(paths.VibeConfigPath);

        switch (installers.RegisterVibeMcp()) {
            case TomlConfigFile.Outcome.Updated:
                writeLine($"  [green]✓[/] Vibe MCP servers registered ([dim]{configPath}[/])");

                return true;
            case TomlConfigFile.Outcome.Unchanged:
                writeLine("  [dim]· Vibe MCP servers already registered — no change needed[/]");

                return false;
            default:
                writeLine($"  [yellow]⚠[/] Could not register Vibe MCP servers in {configPath} — see README to add them manually.");

                return false;
        }
    }

    static bool HandleGrokMcp(Options options, DetectedAgents detected, Paths paths, Installers installers, Action<string> writeLine) {
        if (!detected.Grok || options.SkipGrokMcp || (options.SkipGrok && !options.ToolsIndependentOfCapture)
            || installers.RegisterGrokMcp is not { } register) return false;

        var configPath = Markup.Escape(paths.GrokConfigPath);
        switch (register()) {
            case TomlConfigFile.Outcome.Updated:
                writeLine($"  [green]✓[/] Grok Build MCP servers registered ([dim]{configPath}[/]). Restart Grok Build to load them.");
                return true;
            case TomlConfigFile.Outcome.Failed:
                writeLine($"  [yellow]⚠[/] Could not register Grok Build MCP servers in {configPath}.");
                return false;
            default:
                return false;
        }
    }

    static bool HandleMuseHooks(
            Options            options,
            DetectedAgents     detected,
            Paths              paths,
            Installers         installers,
            Action<string>     writeLine,
            out bool           toolsEligible
        ) {
        toolsEligible = false;

        if (!detected.Muse) {
            writeLine("  [dim]· Muse Code not detected — skipping[/]");

            return false;
        }

        writeLine("  [green]✓[/] Muse Code detected");

        if (options.SkipMuse && (options.SkipMuseMcp || !options.ToolsIndependentOfCapture)) {
            writeLine("  [dim]· Muse Code hooks skipped by flag[/]");

            return false;
        }

        // settings.json writes the bare "kcap hook --muse" command and relies on Muse finding it on PATH.
        if (!installers.CapacitorOnPath()) {
            writeLine("  [yellow]⚠[/] Muse hooks not installed — 'kcap' is not on PATH.");
            writeLine("    [dim]" + Markup.Escape(InstallProvenance.NotOnPathHint()) + "[/]");

            return false;
        }

        // Only reachable with ToolsIndependentOfCapture: the flag-only opt-out returned above.
        if (options.SkipMuse) {
            toolsEligible = true;

            writeLine("  [dim]· Muse Code capture declined — registering the MCP servers only[/]");

            return false;
        }

        var edit = installers.InstallMuseHooks?.Invoke(paths.MuseSettingsPath) ?? SettingsEdit.Failed;

        if (!Installed(edit)) {
            // Hooks and MCP servers share settings.json, so a file that will not take one will not take the other.
            writeLine("  [yellow]⚠[/] Could not install Muse hooks for every event — settings.json must be valid JSON with a hooks object of arrays.");

            return false;
        }

        toolsEligible = true;

        if (edit == SettingsEdit.Unchanged) {
            writeLine(AlreadyInstalledLine("Muse hooks"));
        } else {
            writeLine($"  [green]✓[/] Muse hooks installed ({Markup.Escape(paths.MuseSettingsPath)})");
            writeLine("  [dim]  Note: Muse loads hook config at startup — restart any running muse session to pick them up.[/]");
        }

        return true;
    }

    static bool HandleMuseMcp(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           museToolsEligible
        ) {
        if (installers.RegisterMuseMcp is null || !museToolsEligible || options.SkipMuseMcp) return false;

        var configPath = Markup.Escape(paths.MuseSettingsPath);

        switch (installers.RegisterMuseMcp()) {
            case JsonMcpConfigWriter.Change.Updated:
                writeLine($"  [green]✓[/] Muse MCP servers registered ([dim]{configPath}[/])");

                return true;
            case JsonMcpConfigWriter.Change.Unchanged:
                writeLine("  [dim]· Muse MCP servers already registered — no change needed[/]");

                return false;
            default:
                writeLine($"  [yellow]⚠[/] Could not register Muse MCP servers in {configPath} — see README to add them manually.");

                return false;
        }
    }

    static bool HandlePiExtension(
            Options            options,
            DetectedAgents     detected,
            Paths              paths,
            Installers         installers,
            Action<string>     writeLine,
            out bool           selected,
            out bool           toolsEligible
        ) {
        // `selected` = the user opted into Pi (detected + not skipped, InstallAgents true) AND
        // kcap is on PATH — i.e. a full Pi integration was requested. It stays true even when the
        // ingest-extension WRITE fails, so the independent MCP-bridge extension + ~/.pi/agent/AGENTS.md
        // can still be installed; the bool return still reflects only actual ingest-write success.
        //
        // `toolsEligible` is deliberately WIDER: it survives --skip-pi-hooks, because declining
        // capture is not declining the MCP bridge. See HandleCursorHooks.
        selected      = false;
        toolsEligible = false;

        if (!detected.Pi) {
            writeLine("  [dim]· Pi not detected — skipping[/]");

            return false;
        }

        writeLine("  [green]✓[/] Pi detected");

        if (options.SkipPi && (options.SkipPiMcp || !options.ToolsIndependentOfCapture)) {
            writeLine("  [dim]· Pi extension skipped by flag[/]");

            return false;
        }

        // Pi has no shell hooks — the extensions (kcap.ts / kcap-mcp.ts) shell out to
        // the bare "kcap" command, so pi must find kcap on PATH (same precheck as the
        // Cursor/Copilot branches).
        if (!installers.CapacitorOnPath()) {
            writeLine("  [yellow]⚠[/] Pi extension not installed — 'kcap' is not on PATH.");
            writeLine("    [dim]" + Markup.Escape(InstallProvenance.NotOnPathHint()) + "[/]");

            return false;
        }

        if (options.SkipPi) {
            toolsEligible = true;   // skipped, not failed — see HandleCursorHooks

            writeLine("  [dim]· Pi capture declined — installing the MCP bridge only[/]");

            return false;
        }

        if (installers.InstallPiExtension is null) return false;

        // Both set BEFORE the write, unlike the Cursor/Copilot/Gemini/OpenCode branches: Pi's MCP
        // bridge and AGENTS.md are separate files, so a failed ingest write says nothing about them.
        selected      = true;
        toolsEligible = true;

        var edit = installers.InstallPiExtension(paths.PiExtensionPath);

        if (!Installed(edit)) {
            writeLine("  [yellow]⚠[/] Could not write the Pi extension file.");

            return false;
        }

        if (edit == SettingsEdit.Unchanged) {
            writeLine(AlreadyInstalledLine("Pi extension"));
        } else {
            writeLine($"  [green]✓[/] Pi extension installed ({Markup.Escape(paths.PiExtensionPath)})");
            writeLine("  [dim]  Note: Pi loads extensions at startup — restart any running pi session to pick it up.[/]");
        }

        return true;
    }

    /// <summary>
    /// Installs the kcap MCP-bridge extension (<c>~/.pi/agent/extensions/kcap-mcp.ts</c>). Pi has no
    /// JSON <c>mcpServers</c> config, so the "MCP" for Pi is this extension file — spawning the
    /// <c>kcap mcp &lt;name&gt;</c> servers and registering their tools. Gated on
    /// <paramref name="piToolsEligible"/> — Pi is here and kcap is on PATH — rather than on the
    /// ingest-write result, and on <see cref="Options.SkipPiMcp"/>.
    /// </summary>
    static bool HandlePiMcp(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           piToolsEligible
        ) {
        if (installers.InstallPiMcp is null || !piToolsEligible || options.SkipPiMcp) return false;

        var path = Markup.Escape(paths.PiMcpExtensionPath);

        var edit = installers.InstallPiMcp(paths.PiMcpExtensionPath);

        if (Installed(edit)) {
            writeLine(edit == SettingsEdit.Unchanged
                ? AlreadyInstalledLine("Pi MCP extension")
                : $"  [green]✓[/] Pi MCP extension installed ([dim]{path}[/])");

            return true;
        }

        writeLine($"  [yellow]⚠[/] Could not write the Pi MCP extension ({path}).");

        return false;
    }

    /// <summary>
    /// Installs kcap's agent-instructions block into Pi's global <c>~/.pi/agent/AGENTS.md</c> so Pi's
    /// model is steered toward the kcap MCP tools. Gated on the user having SELECTED Pi (same trigger
    /// as <see cref="HandlePiMcp"/>) and on <see cref="Options.SkipPiInstructions"/>. Non-destructive:
    /// only kcap's marker-delimited block is written.
    /// </summary>
    static bool HandlePiInstructions(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           piSelected
        ) {
        if (installers.InstallPiInstructions is null || !piSelected || options.SkipPiInstructions) return false;

        var path = Markup.Escape(paths.PiAgentsMdPath);

        switch (installers.InstallPiInstructions()) {
            case AgentInstructionsWriter.Change.Updated:
                writeLine($"  [green]✓[/] Pi instructions installed ([dim]{path}[/])");

                return true;
            case AgentInstructionsWriter.Change.Unchanged:
                writeLine("  [dim]· Pi instructions already up to date — no change needed[/]");

                return false;
            default:
                writeLine($"  [yellow]⚠[/] Could not write Pi instructions to {path}.");

                return false;
        }
    }

    static bool HandleOpenCodeExtension(
            Options            options,
            DetectedAgents     detected,
            Paths              paths,
            Installers         installers,
            Action<string>     writeLine,
            out bool           toolsEligible
        ) {
        // Independent of the plugin — see HandleCursorHooks.
        toolsEligible = false;

        if (!detected.OpenCode) {
            writeLine("  [dim]· OpenCode not detected — skipping[/]");

            return false;
        }

        writeLine("  [green]✓[/] OpenCode detected");

        if (options.SkipOpenCode && (options.SkipOpenCodeMcp || !options.ToolsIndependentOfCapture)) {
            writeLine("  [dim]· OpenCode plugin skipped by flag[/]");

            return false;
        }

        // OpenCode has no shell hooks — the plugin (kcap.ts) shells out to the bare
        // "kcap hook --opencode" command, so OpenCode must find kcap on PATH (same
        // precheck as the Pi/Cursor/Copilot branches).
        if (!installers.CapacitorOnPath()) {
            writeLine("  [yellow]⚠[/] OpenCode plugin not installed — 'kcap' is not on PATH.");
            writeLine("    [dim]" + Markup.Escape(InstallProvenance.NotOnPathHint()) + "[/]");

            return false;
        }

        // kcap.ts and opencode.json's mcp block are separate files — see HandleCursorHooks.
        toolsEligible = true;

        if (options.SkipOpenCode) {
            writeLine("  [dim]· OpenCode capture declined — registering the MCP servers only[/]");

            return false;
        }

        if (installers.InstallOpenCodeExtension is null) return false;

        var edit = installers.InstallOpenCodeExtension(paths.OpenCodeExtensionPath);

        if (!Installed(edit)) {
            writeLine("  [yellow]⚠[/] Could not write the OpenCode plugin file.");

            return false;
        }

        if (edit == SettingsEdit.Unchanged) {
            writeLine(AlreadyInstalledLine("OpenCode plugin"));
        } else {
            writeLine($"  [green]✓[/] OpenCode plugin installed ({Markup.Escape(paths.OpenCodeExtensionPath)})");
            writeLine("  [dim]  Note: OpenCode loads plugins at startup — restart any running opencode session to pick it up.[/]");
        }

        if (OpenCodeVersionFloor.UpgradeNotice(installers.OpenCodeVersion?.Invoke()) is { } upgrade)
            writeLine($"  [yellow]⚠[/] {Markup.Escape(upgrade)}");

        return true;
    }

    static bool HandleAntigravityHooks(
            Options            options,
            DetectedAgents     detected,
            Paths              paths,
            Installers         installers,
            Action<string>     writeLine,
            out bool           selected,
            out bool           toolsEligible
        ) {
        // `selected` = Antigravity opted-in (detected + not skipped, InstallAgents true) AND kcap on
        // PATH; stays true even if the hooks.json write fails, so the SEPARATE mcp_config.json / shared
        // GEMINI.md / ~/.gemini/skills still install. The bool return reflects only hook-write success.
        //
        // `toolsEligible` is deliberately WIDER: it survives --skip-antigravity-hooks, because
        // declining capture is not declining the MCP servers. See HandleCursorHooks.
        selected      = false;
        toolsEligible = false;

        if (!detected.Antigravity) {
            writeLine("  [dim]· Antigravity not detected — skipping[/]");

            return false;
        }

        writeLine("  [green]✓[/] Antigravity detected");

        if (options.SkipAntigravity && (options.SkipAntigravityMcp || !options.ToolsIndependentOfCapture)) {
            writeLine("  [dim]· Antigravity hooks skipped by flag[/]");

            return false;
        }

        // Antigravity's hooks.json runs the bare "kcap hook --antigravity" command, so
        // Antigravity must find kcap on PATH (same precheck as the OpenCode/Pi branches).
        if (!installers.CapacitorOnPath()) {
            writeLine("  [yellow]⚠[/] Antigravity hooks not installed — 'kcap' is not on PATH.");
            writeLine("    [dim]" + Markup.Escape(InstallProvenance.NotOnPathHint()) + "[/]");

            return false;
        }

        if (options.SkipAntigravity) {
            toolsEligible = true;   // skipped, not failed — see HandleCursorHooks

            writeLine("  [dim]· Antigravity capture declined — registering the MCP servers only[/]");

            return false;
        }

        if (installers.InstallAntigravityHooks is null) return false;

        // Both set BEFORE the write, unlike the Cursor/Copilot/Gemini/OpenCode branches: Antigravity's
        // mcp_config.json, GEMINI.md and skills dir are separate from hooks.json.
        selected      = true;
        toolsEligible = true;

        var edit = installers.InstallAntigravityHooks(paths.AntigravityHooksPath);

        if (!Installed(edit)) {
            writeLine("  [yellow]⚠[/] Could not write the Antigravity hooks file.");

            return false;
        }

        if (edit == SettingsEdit.Unchanged) {
            writeLine(AlreadyInstalledLine("Antigravity hooks"));
        } else {
            writeLine($"  [green]✓[/] Antigravity hooks installed ({Markup.Escape(paths.AntigravityHooksPath)})");
            writeLine("  [dim]  Note: Antigravity loads hooks at startup — restart it to pick them up.[/]");
        }

        return true;
    }

    /// <summary>
    /// Registers the kcap MCP servers in Antigravity's own <c>~/.gemini/config/mcp_config.json</c>
    /// (Standard shape). Gated on <c>antigravityToolsEligible</c> — Antigravity is here and kcap is
    /// on PATH — rather than on the hooks having installed, and on
    /// <see cref="Options.SkipAntigravityMcp"/>. No prompt: registration is non-destructive.
    /// </summary>
    static bool HandleAntigravityMcp(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           antigravityToolsEligible
        ) {
        if (installers.RegisterAntigravityMcp is null || !antigravityToolsEligible || options.SkipAntigravityMcp) return false;

        var configPath = Markup.Escape(paths.AntigravityMcpPath);

        switch (installers.RegisterAntigravityMcp()) {
            case JsonMcpConfigWriter.Change.Updated:
                writeLine($"  [green]✓[/] Antigravity MCP servers registered ([dim]{configPath}[/])");

                return true;
            case JsonMcpConfigWriter.Change.Unchanged:
                writeLine("  [dim]· Antigravity MCP servers already registered — no change needed[/]");

                return false;
            default:
                writeLine($"  [yellow]⚠[/] Could not register Antigravity MCP servers in {configPath} — see README to add them manually.");

                return false;
        }
    }

    /// <summary>
    /// Installs kcap's steering block into the shared <c>~/.gemini/GEMINI.md</c> (read by both
    /// Antigravity and the Gemini CLI). Gated on SELECTED + <see cref="Options.SkipAntigravityInstructions"/>.
    /// </summary>
    static bool HandleAntigravityInstructions(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           antigravitySelected
        ) {
        if (installers.InstallAntigravityInstructions is null || !antigravitySelected || options.SkipAntigravityInstructions) return false;

        var path = Markup.Escape(paths.AntigravityInstructionsPath);

        switch (installers.InstallAntigravityInstructions()) {
            case AgentInstructionsWriter.Change.Updated:
                writeLine($"  [green]✓[/] Antigravity instructions installed ([dim]{path}[/])");

                return true;
            case AgentInstructionsWriter.Change.Unchanged:
                writeLine("  [dim]· Antigravity instructions already up to date — no change needed[/]");

                return false;
            default:
                writeLine($"  [yellow]⚠[/] Could not write Antigravity instructions to {path}.");

                return false;
        }
    }

    /// <summary>
    /// Installs the kcap skills into <c>~/.gemini/skills</c> — where Antigravity reads them (it does
    /// NOT read the agent-agnostic <c>~/.agents/skills</c>). Reuses the shared skills installer +
    /// marker (targeting the Antigravity skills dir). Gated on SELECTED + <see cref="Options.SkipAntigravitySkills"/>.
    /// </summary>
    static bool HandleAntigravitySkills(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           antigravitySelected
        ) {
        if (!antigravitySelected || options.SkipAntigravitySkills) return false;

        var dst = paths.AntigravitySkillsDir;

        if (installers.AgentSkillsCurrent?.Invoke(dst) == true) {
            writeLine("  [dim]· Antigravity skills already up to date — no change needed[/]");

            return false;
        }

        if (paths.PluginDir is null) {
            writeLine("  [yellow]⚠[/] Antigravity skills could not be installed (plugin directory not found).");

            return false;
        }

        var src = Path.Combine(paths.PluginDir, "skills");

        if (installers.InstallAgentSkills(src, dst) is { } failure) {
            SkillsCopyFailed("Antigravity skills", dst, failure, writeLine);

            return false;
        }

        writeLine($"  [green]✓[/] Antigravity skills installed ([dim]{Markup.Escape(dst)}[/])");

        return true;
    }

    /// <summary>
    /// Which detected vendors count as an audience for the shared <c>~/.agents/skills</c> tree.
    ///
    /// <para>The whole set on the terminal path, where one prompt consented to skills for everything
    /// detected. On the browser path — <see cref="Options.ToolsIndependentOfCapture"/> — a vendor
    /// whose tools were turned off drops out, whether or not it records: the skills are tools, and
    /// <c>kcap plugin install</c> skips them for the same answer.</para>
    /// </summary>
    static DetectedAgents SkillsAudience(Options options, DetectedAgents detected) {
        if (!options.ToolsIndependentOfCapture) return detected;

        return detected with {
            Codex    = detected.Codex && !options.SkipCodex,
            Cursor   = detected.Cursor && !options.SkipCursorMcp,
            Copilot  = detected.Copilot && !options.SkipCopilotMcp,
            Gemini   = detected.Gemini && !options.SkipGeminiMcp,
            Pi       = detected.Pi && !options.SkipPiMcp,
            OpenCode = detected.OpenCode && !options.SkipOpenCodeMcp,
            Vibe     = detected.Vibe && !options.SkipMistralVibeMcp,
            Grok     = detected.Grok && !options.SkipGrokMcp,
            Muse     = detected.Muse && !options.SkipMuseMcp
        };
    }

    /// <summary>The detected vendors that read <c>~/.agents/skills</c>. Kiro and Antigravity read
    /// their own trees, and Claude gets its skills from the plugin.</summary>
    static IEnumerable<HarnessId> SharedSkillsReaders(DetectedAgents d) {
        if (d.Codex) yield return HarnessId.Codex;
        if (d.Cursor) yield return HarnessId.Cursor;
        if (d.Copilot) yield return HarnessId.Copilot;
        if (d.Gemini) yield return HarnessId.Gemini;
        if (d.Pi) yield return HarnessId.Pi;
        if (d.OpenCode) yield return HarnessId.OpenCode;
        if (d.Vibe) yield return HarnessId.MistralVibe;
        if (d.Grok) yield return HarnessId.Grok;
        if (d.Muse) yield return HarnessId.Muse;
    }

    /// <summary>
    /// Installs the shared kcap skills once for every vendor in <paramref name="audience"/>, and records
    /// those vendors as the tree's consumers. Idempotent: current skills are not copied again.
    /// </summary>
    static bool HandleAgentSkills(
            DetectedAgents     audience,
            DetectedAgents     detected,
            Paths              paths,
            Installers         installers,
            Action<string>     writeLine
        ) {
        var readers = SharedSkillsReaders(audience).ToList();

        if (readers.Count == 0) return false;

        var consumersBefore = installers.ReadAgentSkillsConsumers?.Invoke(paths.AgentsSkillsDir);
        var installed       = PlaceSharedSkills(audience, paths, installers, writeLine);

        if (installed is null) return false;

        installers.WriteAgentSkillsConsumers?.Invoke(
            paths.AgentsSkillsDir, (consumersBefore ?? FrozenSet<string>.Empty).Concat(readers.Select(r => r.VendorId)));

        // Every reader discovers the whole folder, so one left out still sees what the others asked for.
        var leftOut = SharedSkillsReaders(detected).Except(readers).ToList();
        if (leftOut.Count > 0)
            writeLine($"    [dim]{Markup.Escape(string.Join(", ", leftOut.Select(HarnessRegistry.NameOf)))} "
                    + $"{(leftOut.Count == 1 ? "reads" : "read")} the same shared folder, so the kcap skills stay visible there too.[/]");

        return installed.Value;
    }

    static void SkillsCopyFailed(string what, string dst, SkillsInstallFailure failure, Action<string> writeLine) {
        writeLine($"  [yellow]⚠[/] {what} could not be copied to {Markup.Escape(dst)}: {Markup.Escape(failure.Reason)}");

        if (failure.PluginIncomplete) writeLine("    [dim]" + Markup.Escape(InstallProvenance.ReinstallHint()) + "[/]");
    }

    /// <summary>True when this run copied the skills, false when they were already current, null when
    /// they could not be put in place.</summary>
    static bool? PlaceSharedSkills(
            DetectedAgents     detected,
            Paths              paths,
            Installers         installers,
            Action<string>     writeLine
        ) {
        // Checked before the plugin-dir probe: current skills need no source.
        if (installers.AgentSkillsCurrent?.Invoke(paths.AgentsSkillsDir) == true) {
            writeLine("  [dim]· Agent skills already up to date — no change needed[/]");

            // A Cursor-first install can make the marker current without ever running this sweep.
            SweepLegacyCodexSkills(detected, paths, installers);

            return false;
        }

        if (paths.PluginDir is null) {
            writeLine("  [yellow]⚠[/] Agent skills could not be installed (plugin directory not found).");

            return null;
        }

        var src = Path.Combine(paths.PluginDir, "skills");

        if (installers.InstallAgentSkills(src, paths.AgentsSkillsDir) is { } failure) {
            SkillsCopyFailed("Agent skills", paths.AgentsSkillsDir, failure, writeLine);

            return null;
        }

        writeLine($"  [green]✓[/] Agent skills installed (user: {Markup.Escape(paths.AgentsSkillsDir)})");
        writeLine($"    [dim]{string.Join(", ", AgentsSkillsInstaller.SourceNames.Select(n => "kcap-" + n))}[/]");

        SweepLegacyCodexSkills(detected, paths, installers);

        return true;
    }

    /// <summary>
    /// Codex-specific: removes the legacy <c>~/.codex/skills/kcap-*</c> folders
    /// left by pre-migration installer versions (Codex reads <c>~/.agents/skills</c> now).
    /// Runs only when Codex is detected <em>and</em> the shared skills are in place this
    /// run (freshly installed or already current) — never on the declined / copy-failed /
    /// no-plugin paths, so we don't strip a Codex user's skills with no replacement.
    /// </summary>
    static void SweepLegacyCodexSkills(DetectedAgents detected, Paths paths, Installers installers) {
        if (detected.Codex) installers.CleanLegacyCodexSkills(paths.LegacyCodexSkillsDir);
    }

    static bool HandleCodexHooks(
            Options            options,
            DetectedAgents     detected,
            Paths              paths,
            Installers         installers,
            Action<string>     writeLine
        ) {
        if (!detected.Codex) {
            writeLine("  [dim]· Codex CLI not found on PATH — skipping[/]");

            return false;
        }

        writeLine("  [green]✓[/] Codex CLI detected");

        if (options.SkipCodex) {
            writeLine("  [dim]· Codex CLI hooks skipped by flag[/]");

            return false;
        }

        var edit = installers.InstallCodexHooks(paths.CodexHooksPath);

        if (!Installed(edit)) {
            writeLine("  [yellow]⚠[/] Could not write Codex hooks file.");

            return false;
        }

        if (edit == SettingsEdit.Unchanged) {
            writeLine(AlreadyInstalledLine("Codex hooks"));
        } else {
            writeLine($"  [green]✓[/] Codex hooks installed (user: {Markup.Escape(paths.CodexHooksPath)})");
        }

        return true;
    }

    /// <summary>
    /// Codex runs the agent's shell tool in a network-blocked sandbox, so kcap
    /// skills (which shell out to <c>kcap …</c>) can't reach the kcap server. After
    /// Codex hooks install, offer to enable sandbox network access for the configured
    /// server(s) via <see cref="Installers.EnableCodexNetworkAccess"/>. Gated on hooks
    /// actually installing — there's nothing to fix if the Codex integration is off.
    /// </summary>
    static bool HandleCodexNetworkAccess(
            Options            options,
            Paths              paths,
            Installers         installers,
            Func<string, bool> prompt,
            Action<string>     writeLine,
            bool               codexHooksInstalled
        ) {
        if (!codexHooksInstalled || installers.EnableCodexNetworkAccess is null) return false;

        if (options.SkipCodexNetworkAccess) {
            writeLine("  [dim]· Codex sandbox network access left unchanged (--skip-codex-network-access)[/]");

            return false;
        }

        writeLine("  [dim]  kcap skills (recap, errors, …) run in Codex's sandbox, which blocks network by default.[/]");

        var shouldApply = options.NoPrompt
            || prompt("Allow Codex's sandbox to reach your kcap server(s) so kcap skills work?");

        if (!shouldApply) {
            writeLine("  [dim]· Codex sandbox network access not changed — kcap skills may prompt for escalation (see README)[/]");

            return false;
        }

        var configPath = Markup.Escape(paths.CodexConfigTomlPath);

        switch (installers.EnableCodexNetworkAccess()) {
            case CodexConfigToml.Change.Updated:
                writeLine($"  [green]✓[/] Codex sandbox network access enabled for kcap ([dim]{configPath}[/])");

                return true;
            case CodexConfigToml.Change.Unchanged:
                writeLine("  [dim]· Codex sandbox already allows network access — no change needed[/]");

                return false;
            default:
                writeLine($"  [yellow]⚠[/] Could not update {configPath} — enable Codex sandbox network access manually (see README).");

                return false;
        }
    }

    /// <summary>
    /// Registers the kcap MCP servers (<see cref="KcapMcpServers.ForCodex"/>) in
    /// <c>~/.codex/config.toml</c> via <see cref="Installers.RegisterCodexMcp"/> so Codex
    /// CLI picks them up with no manual TOML edit. Gated on Codex hooks installing — the
    /// same "full Codex integration" trigger as skills. No prompt: registration is
    /// non-destructive (only adds missing kcap servers) and mirrors how the Claude plugin
    /// auto-registers its MCP servers.
    /// </summary>
    static bool HandleCodexMcp(
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           codexHooksInstalled
        ) {
        if (!codexHooksInstalled || installers.RegisterCodexMcp is null) return false;

        var configPath = Markup.Escape(paths.CodexConfigTomlPath);

        switch (installers.RegisterCodexMcp()) {
            case CodexConfigToml.Change.Updated:
                writeLine($"  [green]✓[/] Codex MCP servers registered: {string.Join(", ", KcapMcpServers.ForCodex.Select(s => s.Name))} ([dim]{configPath}[/])");

                return true;
            case CodexConfigToml.Change.Unchanged:
                writeLine("  [dim]· Codex MCP servers already registered — no change needed[/]");

                return false;
            default:
                writeLine($"  [yellow]⚠[/] Could not register Codex MCP servers in {configPath} — see README to add them manually.");

                return false;
        }
    }

    static bool HandleCursorHooks(
            Options            options,
            DetectedAgents     detected,
            Paths              paths,
            Installers         installers,
            Action<string>     writeLine,
            out bool           toolsEligible
        ) {
        // Registering the MCP servers is a SEPARATE decision from installing the capture hooks:
        // --skip-cursor-hooks alone opts out of recording, not of the tools, and the browser's Agents
        // screen offers the two as independent toggles. Both need kcap on PATH, since both write a
        // config that invokes it — so this is set after that precheck rather than before it.
        toolsEligible = false;

        if (!detected.Cursor) {
            writeLine("  [dim]· Cursor not detected — skipping[/]");

            return false;
        }

        writeLine("  [green]✓[/] Cursor detected");

        // A whole-vendor opt-out — which is what --skip-cursor-hooks alone is — short-circuits BEFORE
        // the PATH precheck: nothing will be written either way, so a missing kcap is not this user's
        // problem to hear about. Only a caller that answered the two axes separately gets past here
        // with capture declined.
        if (options.SkipCursor && (options.SkipCursorMcp || !options.ToolsIndependentOfCapture)) {
            writeLine("  [dim]· Cursor hooks skipped by flag[/]");

            return false;
        }

        // hooks.json writes the bare "kcap hook --cursor" command and
        // relies on Cursor finding it on PATH. If kcap isn't on PATH
        // we'd write a config Cursor can't execute — surface a setup error
        // instead. Mirror of PluginCommand.InstallCursor's precheck.
        if (!installers.CapacitorOnPath()) {
            writeLine("  [yellow]⚠[/] Cursor hooks not installed — 'kcap' is not on PATH.");
            writeLine("    [dim]" + Markup.Escape(InstallProvenance.NotOnPathHint()) + "[/]");

            return false;
        }

        // Set here, before the write, because hooks.json and mcp.json are DIFFERENT FILES: neither the
        // user declining capture nor a failed hooks write says anything about whether the MCP servers
        // can be registered. Gemini is the sole exception — its hooks and MCP share settings.json, so
        // a failed write there is real evidence about both.
        toolsEligible = true;

        // Only reachable with ToolsIndependentOfCapture: the flag-only opt-out returned above.
        if (options.SkipCursor) {
            writeLine("  [dim]· Cursor capture declined — registering the MCP servers only[/]");

            return false;
        }

        var edit = installers.InstallCursorHooks(paths.CursorHooksPath);

        if (!Installed(edit)) {
            writeLine("  [yellow]⚠[/] Could not write Cursor hooks file.");

            return false;
        }

        if (edit == SettingsEdit.Unchanged) {
            writeLine(AlreadyInstalledLine("Cursor hooks"));
        } else {
            writeLine($"  [green]✓[/] Cursor hooks installed ({Markup.Escape(paths.CursorHooksPath)})");
        }

        return true;
    }

    /// <summary>
    /// Registers the kcap MCP servers in <c>~/.cursor/mcp.json</c> via
    /// <see cref="Installers.RegisterCursorMcp"/> so Cursor picks them up with no manual
    /// JSON edit. Gated on <c>cursorToolsEligible</c> — Cursor is here and kcap is on PATH —
    /// rather than on the hooks having installed, and on <see cref="Options.SkipCursorMcp"/>.
    /// No prompt: registration is non-destructive (only adds missing kcap servers) and
    /// mirrors how the Claude plugin auto-registers its MCP servers.
    /// </summary>
    static bool HandleCursorMcp(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           cursorToolsEligible
        ) {
        if (installers.RegisterCursorMcp is null || !cursorToolsEligible || options.SkipCursorMcp) return false;

        var configPath = Markup.Escape(paths.CursorMcpPath);

        switch (installers.RegisterCursorMcp()) {
            case JsonMcpConfigWriter.Change.Updated:
                writeLine($"  [green]✓[/] Cursor MCP servers registered ([dim]{configPath}[/])");

                return true;
            case JsonMcpConfigWriter.Change.Unchanged:
                writeLine("  [dim]· Cursor MCP servers already registered — no change needed[/]");

                return false;
            default:
                writeLine($"  [yellow]⚠[/] Could not register Cursor MCP servers in {configPath} — see README to add them manually.");

                return false;
        }
    }

    /// <summary>
    /// Registers the kcap MCP servers in <c>~/.copilot/mcp-config.json</c> via
    /// <see cref="Installers.RegisterCopilotMcp"/> so Copilot picks them up with no manual
    /// JSON edit. Gated on <c>copilotToolsEligible</c> — Copilot is here and kcap is on PATH —
    /// rather than on the hooks having installed, and on <see cref="Options.SkipCopilotMcp"/>.
    /// No prompt: registration is non-destructive (only adds missing kcap servers).
    /// </summary>
    static bool HandleCopilotMcp(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           copilotToolsEligible
        ) {
        if (installers.RegisterCopilotMcp is null || !copilotToolsEligible || options.SkipCopilotMcp) return false;

        var configPath = Markup.Escape(paths.CopilotMcpPath);

        switch (installers.RegisterCopilotMcp()) {
            case JsonMcpConfigWriter.Change.Updated:
                writeLine($"  [green]✓[/] Copilot MCP servers registered ([dim]{configPath}[/])");
                writeLine(CopilotMcpNote);

                return true;
            case JsonMcpConfigWriter.Change.Unchanged:
                writeLine("  [dim]· Copilot MCP servers already registered — no change needed[/]");

                return false;
            default:
                writeLine($"  [yellow]⚠[/] Could not register Copilot MCP servers in {configPath} — see README to add them manually.");

                return false;
        }
    }

    /// <summary>Turns on Copilot's user-wide tool search when the user has not set it, beside the MCP registration it
    /// exists for, so it is skipped with <see cref="Options.SkipCopilotMcp"/> too.</summary>
    static bool HandleCopilotToolSearch(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           copilotToolsEligible
        ) {
        if (installers.EnableCopilotToolSearch is null || !copilotToolsEligible || options.SkipCopilotMcp || options.SkipCopilotToolSearch)
            return false;

        switch (installers.EnableCopilotToolSearch()) {
            case SettingsEdit.Changed:
                writeLine($"  [green]✓[/] {Markup.Escape(PluginCommand.CopilotToolSearchOnLine(paths.CopilotSettingsPath))}");

                return true;
            case SettingsEdit.Unchanged:
                if (CopilotToolSearch.IsTurnedOff(paths.CopilotSettingsPath))
                    writeLine($"  [dim]· {Markup.Escape(PluginCommand.CopilotToolSearchOffLine(paths.CopilotSettingsPath))}[/]");

                return false;
            case SettingsEdit.Failed when CopilotToolSearch.IsTurnedOff(paths.CopilotSettingsPath):
                writeLine($"  [yellow]⚠[/] {Markup.Escape(PluginCommand.CopilotToolSearchMarkerLine(paths.CopilotSettingsPath))}");

                return false;
            default:
                writeLine($"  [yellow]⚠[/] Could not turn on Copilot tool search in {Markup.Escape(paths.CopilotSettingsPath)}; run `copilot config toolSearch true` to turn it on.");

                return false;
        }
    }

    /// <summary>
    /// Installs kcap's agent-instructions block into <c>~/.copilot/copilot-instructions.md</c> via
    /// <see cref="Installers.InstallCopilotInstructions"/> so Copilot's model is steered toward the
    /// kcap MCP tools. Gated on Copilot hooks installing — same "full Copilot integration" trigger
    /// as <see cref="HandleCopilotMcp"/> — and on <see cref="Options.SkipCopilotInstructions"/>.
    /// Non-destructive: only kcap's marker-delimited block is written.
    /// </summary>
    static bool HandleCopilotInstructions(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           copilotHooksInstalled
        ) {
        if (installers.InstallCopilotInstructions is null || !copilotHooksInstalled || options.SkipCopilotInstructions) return false;

        var path = Markup.Escape(paths.CopilotInstructionsPath);

        switch (installers.InstallCopilotInstructions()) {
            case AgentInstructionsWriter.Change.Updated:
                writeLine($"  [green]✓[/] Copilot instructions installed ([dim]{path}[/])");

                return true;
            case AgentInstructionsWriter.Change.Unchanged:
                writeLine("  [dim]· Copilot instructions already up to date — no change needed[/]");

                return false;
            default:
                writeLine($"  [yellow]⚠[/] Could not write Copilot instructions to {path}.");

                return false;
        }
    }

    /// <summary>
    /// Registers the kcap MCP servers into Gemini's shared <c>~/.gemini/settings.json</c>
    /// (<c>mcpServers</c> block) via <see cref="Installers.RegisterGeminiMcp"/> so Gemini picks them
    /// up with no manual JSON edit. Gated on <c>geminiToolsEligible</c> — which for Gemini alone
    /// DOES require the hooks write to have succeeded, since both live in settings.json —
    /// <see cref="Options.SkipGeminiMcp"/>. No prompt: registration is non-destructive (only adds
    /// missing kcap servers, preserving the user's other settings).
    /// </summary>
    static bool HandleGeminiMcp(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           geminiToolsEligible
        ) {
        if (installers.RegisterGeminiMcp is null || !geminiToolsEligible || options.SkipGeminiMcp) return false;

        // MCP servers live in the same settings.json as the hooks.
        var configPath = Markup.Escape(paths.GeminiSettingsPath);

        switch (installers.RegisterGeminiMcp()) {
            case JsonMcpConfigWriter.Change.Updated:
                writeLine($"  [green]✓[/] Gemini MCP servers registered ([dim]{configPath}[/])");

                return true;
            case JsonMcpConfigWriter.Change.Unchanged:
                writeLine("  [dim]· Gemini MCP servers already registered — no change needed[/]");

                return false;
            default:
                writeLine($"  [yellow]⚠[/] Could not register Gemini MCP servers in {configPath} — see README to add them manually.");

                return false;
        }
    }

    /// <summary>
    /// Installs kcap's agent-instructions block into Gemini's global <c>~/.gemini/GEMINI.md</c> via
    /// <see cref="Installers.InstallGeminiInstructions"/> so Gemini's model is steered toward the
    /// kcap MCP tools. Gated on Gemini hooks installing — same "full Gemini integration" trigger as
    /// <see cref="HandleGeminiMcp"/> — and on <see cref="Options.SkipGeminiInstructions"/>.
    /// Non-destructive: only kcap's marker-delimited block is written.
    /// </summary>
    static bool HandleGeminiInstructions(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           geminiSelected
        ) {
        if (installers.InstallGeminiInstructions is null || !geminiSelected || options.SkipGeminiInstructions) return false;

        var path = Markup.Escape(paths.GeminiInstructionsPath);

        switch (installers.InstallGeminiInstructions()) {
            case AgentInstructionsWriter.Change.Updated:
                writeLine($"  [green]✓[/] Gemini instructions installed ([dim]{path}[/])");

                return true;
            case AgentInstructionsWriter.Change.Unchanged:
                writeLine("  [dim]· Gemini instructions already up to date — no change needed[/]");

                return false;
            default:
                writeLine($"  [yellow]⚠[/] Could not write Gemini instructions to {path}.");

                return false;
        }
    }

    /// <summary>
    /// Registers the kcap MCP servers in OpenCode's <c>~/.config/opencode/opencode.json</c> via
    /// <see cref="Installers.RegisterOpenCodeMcp"/>. Gated on <c>openCodeToolsEligible</c> — OpenCode
    /// is here and kcap is on PATH — rather than on the plugin having installed, and on
    /// <see cref="Options.SkipOpenCodeMcp"/>. Non-destructive + idempotent.
    /// </summary>
    static bool HandleOpenCodeMcp(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           openCodeToolsEligible
        ) {
        if (installers.RegisterOpenCodeMcp is null || !openCodeToolsEligible || options.SkipOpenCodeMcp) return false;

        var configPath = Markup.Escape(paths.OpenCodeMcpPath);

        switch (installers.RegisterOpenCodeMcp()) {
            case JsonMcpConfigWriter.Change.Updated:
                writeLine($"  [green]✓[/] OpenCode MCP servers registered ([dim]{configPath}[/])");

                return true;
            case JsonMcpConfigWriter.Change.Unchanged:
                writeLine("  [dim]· OpenCode MCP servers already registered — no change needed[/]");

                return false;
            default:
                writeLine($"  [yellow]⚠[/] Could not register OpenCode MCP servers in {configPath} — see README to add them manually.");

                return false;
        }
    }

    /// <summary>
    /// Installs kcap's agent-instructions block into OpenCode's <c>~/.config/opencode/AGENTS.md</c>
    /// via <see cref="Installers.InstallOpenCodeInstructions"/>. Gated on the OpenCode plugin
    /// installing and on <see cref="Options.SkipOpenCodeInstructions"/>. Non-destructive: only
    /// kcap's marker-delimited block is written.
    /// </summary>
    static bool HandleOpenCodeInstructions(
            Options        options,
            Paths          paths,
            Installers     installers,
            Action<string> writeLine,
            bool           openCodeExtensionInstalled
        ) {
        if (installers.InstallOpenCodeInstructions is null || !openCodeExtensionInstalled || options.SkipOpenCodeInstructions) return false;

        var path = Markup.Escape(paths.OpenCodeInstructionsPath);

        switch (installers.InstallOpenCodeInstructions()) {
            case AgentInstructionsWriter.Change.Updated:
                writeLine($"  [green]✓[/] OpenCode instructions installed ([dim]{path}[/])");

                return true;
            case AgentInstructionsWriter.Change.Unchanged:
                writeLine("  [dim]· OpenCode instructions already up to date — no change needed[/]");

                return false;
            default:
                writeLine($"  [yellow]⚠[/] Could not write OpenCode instructions to {path}.");

                return false;
        }
    }

    static bool HandleClaude(
            Options            options,
            DetectedAgents     detected,
            Paths              paths,
            Installers         installers,
            Action<string>     writeLine
        ) {
        if (!detected.Claude) {
            writeLine("  [dim]· Claude Code not found on PATH — skipping[/]");

            return false;
        }

        writeLine("  [green]✓[/] Claude Code detected");

        if (options.SkipClaude) {
            writeLine("  [dim]· Claude Code plugin skipped by flag[/]");

            return false;
        }

        if (paths.PluginDir is null) {
            writeLine("  [yellow]⚠[/] Plugin directory not found.");
            writeLine("    [dim]" + Markup.Escape(InstallProvenance.ReinstallHint()) + "[/]");

            return false;
        }

        var edit = installers.InstallClaudePlugin(paths.ClaudeSettingsPath, paths.PluginDir);

        if (!Installed(edit)) {
            writeLine($"  [yellow]⚠[/] Could not update Claude settings file. Install manually inside Claude Code: [cyan]/plugin install {Markup.Escape(paths.PluginDir)}[/]");

            return false;
        }

        writeLine(edit == SettingsEdit.Unchanged
            ? AlreadyInstalledLine("Claude Code plugin")
            : $"  [green]✓[/] Claude Code plugin installed ({Markup.Escape(paths.ClaudeScopeLabel)}: {Markup.Escape(paths.ClaudeSettingsPath)})");

        if (detected.ClaudeHooksViaPowerShell && ClaudePluginHooks.StartThroughShell(paths.PluginDir)) {
            writeLine("  [yellow]⚠[/] Claude Code finds no Git Bash, so it starts each kcap hook through PowerShell, which can take longer than the hook is allowed, and kcap then misses that event.");
            writeLine("    [dim]Install Git for Windows, or set CLAUDE_CODE_GIT_BASH_PATH to its bash.exe, or install kcap with install.ps1 or the desktop app instead of npm.[/]");
        }

        return true;
    }
}
