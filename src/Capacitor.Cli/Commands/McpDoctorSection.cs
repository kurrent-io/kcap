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
using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli.Commands;

/// <summary>
/// The MCP-registrations section of <c>kcap daemon doctor</c>. Deliberately runs BEFORE the
/// daemon-file early return — a machine with no daemon state still has registrations worth
/// auditing. Three checks:
///
/// <list type="number">
/// <item><b>Duplicate Claude registrations</b> — user/project-scope copies of plugin-shipped
/// kcap servers in <c>~/.claude.json</c> (each costs one extra resident server process per open
/// session). Gated on the kcap Claude plugin actually being installed; classification is
/// structural, never name-only (<see cref="McpRegistrationAudit"/>): only a semantically
/// canonical copy is removable, a divergent same-name entry is reported and preserved.
/// Read-only by default; <c>--clean</c> removes only the canonical duplicates.</item>
/// <item><b>Stale absolute binary paths</b> — Phase-2 registrations point at the native binary,
/// and an npm re-layout can strand them. "Stale" is two-tier: the registered file no longer
/// exists (broken — re-run <c>kcap setup</c>) vs. it differs from the current resolution
/// (outdated — healed by the next <c>kcap setup</c>/<c>kcap update</c>). Only kcap-named
/// entries are inspected.</item>
/// <item><b>Old commands</b> — an entry that still starts a command serving a single toolset. A refresh
/// replaces the ones kcap owns, so one that stays was edited or written by hand. Claude's own config is left out:
/// kcap never writes it, and with the plugin in effect the first check covers it.</item>
/// </list>
///
/// All paths are injected so tests run against fixture files in temp dirs, never the real
/// <c>~/.claude.json</c> or harness configs.
/// </summary>
static class McpDoctorSection {
    /// <summary>One registration file to scan: a display label, its path, and how its kcap entries are read.</summary>
    internal sealed record RegistrationFile(string Label, string Path, Func<string, IReadOnlyList<ConfiguredKcapServer>> Read) {
        /// <param name="blockKey">The JSON block its harness uses ("mcpServers" for most, "mcp" for OpenCode).</param>
        public RegistrationFile(string label, string path, string blockKey)
            : this(label, path, p => McpRegistrationAudit.ReadKcapServers(File.ReadAllTextShared(p), blockKey)) { }
    }

    /// <summary>The user-scope registration files kcap writes (Claude's own config is handled
    /// separately — it carries the duplicate audit too, not just the stale-path scan).</summary>
    internal static IReadOnlyList<RegistrationFile> DefaultRegistrations(HarnessRegistry harnesses) => [
        new(CursorHarness.Name, harnesses.Of<CursorHarness>().Paths.UserMcpJson, "mcpServers"),
        new("Copilot",     harnesses.Of<CopilotHarness>().Paths.McpConfigJson, "mcpServers"),
        new("Kiro",        harnesses.Of<KiroHarness>().Paths.SettingsMcpJson, "mcpServers"),
        new("Gemini",      harnesses.Of<GeminiHarness>().Paths.SettingsJson, "mcpServers"),
        new("OpenCode",    harnesses.Of<OpenCodeHarness>().Paths.McpConfigJson, "mcp"),
        new("Antigravity", harnesses.Of<AntigravityHarness>().Paths.McpConfigJson, "mcpServers"),
        new("Muse",        harnesses.Of<MuseHarness>().Paths.SettingsJson, "mcpServers"),
        new("Muse",        harnesses.Of<MuseHarness>().Paths.SettingsJson, "mcp_servers"),
        new("Codex",       harnesses.Of<CodexHarness>().Paths.ConfigToml, CodexConfigToml.ReadKcapServers),
        new("Grok Build",  harnesses.Of<GrokHarness>().Paths.ConfigToml, _ => GrokConfigToml.ReadKcapServers(harnesses.Of<GrokHarness>().Paths)),
        new("Mistral Vibe", harnesses.Of<MistralVibeHarness>().Paths.ConfigToml, MistralVibeConfigToml.ReadKcapServers),
    ];

    /// <summary>Returns the number of issues found (0 = healthy).</summary>
    public static async Task<int> RunAsync(TextWriter output, bool clean,
                                           string claudeConfigPath, string claudeSettingsPath,
                                           IReadOnlyList<RegistrationFile> registrations,
                                           string? nativeBinaryPath) {
        var issues = 0;
        issues += await AuditClaudeDuplicatesAsync(output, clean, claudeConfigPath, claudeSettingsPath, nativeBinaryPath);
        issues += await AuditEntriesAsync(output, claudeConfigPath, registrations, nativeBinaryPath);

        if (issues == 0) await output.WriteLineAsync("MCP registrations: no issues found.");
        return issues;
    }

    static async Task<int> AuditClaudeDuplicatesAsync(TextWriter output, bool clean,
                                                      string claudeConfigPath, string claudeSettingsPath,
                                                      string? nativeBinaryPath) {
        if (!File.Exists(claudeConfigPath)) return 0;
        // Without an EFFECTIVE plugin (enabled registration + resolvable payload — never the
        // version marker alone) nothing is shadowed: the user-scope entry is the only
        // registration, and cleanup would delete the servers outright.
        if (!ClaudePluginInstaller.IsEffectivelyInstalled(claudeSettingsPath)) return 0;

        string json;
        try { json = await File.ReadAllTextAsync(claudeConfigPath); } catch { return 0; }

        var findings = McpRegistrationAudit.FindClaudeDuplicates(json, nativeBinaryPath);
        if (findings.Count == 0) return 0;

        var duplicates = 0;
        foreach (var f in findings) {
            if (f.Issue == McpRegistrationIssue.OldRegistration) {
                duplicates++;
                await output.WriteLineAsync(
                    $"  outdated MCP registration '{f.Name}' ({f.Scope}) in {claudeConfigPath}: it still works, but the kcap plugin " +
                    $"has the same tools on '{KcapMcpReplacements.ByOldName.GetValueOrDefault(f.Name, f.Name)}'" +
                    (clean ? "" : " — run `kcap daemon doctor --clean` to remove it"));
            } else if (f.Issue == McpRegistrationIssue.CanonicalDuplicate) {
                duplicates++;
                await output.WriteLineAsync(
                    $"  duplicate MCP registration '{f.Name}' ({f.Scope}) in {claudeConfigPath} shadows the " +
                    "kcap plugin entry (costs one extra server process per session)" +
                    (clean ? "" : " — run `kcap daemon doctor --clean` to remove it"));
            } else {
                await output.WriteLineAsync(
                    $"  same-named MCP registration '{f.Name}' ({f.Scope}) in {claudeConfigPath} differs from " +
                    "the kcap plugin entry — left untouched (remove it manually if unintended)");
            }
        }

        if (clean && duplicates > 0) {
            switch (TryCleanClaudeConfig(claudeConfigPath, json, nativeBinaryPath, out var error)) {
                case CleanOutcome.Cleaned:
                    await output.WriteLineAsync($"  removed {duplicates} duplicate MCP registration(s) from {claudeConfigPath}");
                    break;
                case CleanOutcome.Conflicted:
                    await output.WriteLineAsync(
                        $"  {claudeConfigPath} changed while doctor was running — skipped the clean; " +
                        "re-run `kcap daemon doctor --clean`");
                    break;
                case CleanOutcome.Failed:
                    await output.WriteLineAsync($"  could not clean {claudeConfigPath}: {error}");
                    break;
            }
        }

        return findings.Count;
    }

    internal enum CleanOutcome { Cleaned, Conflicted, Failed }

    /// <summary>
    /// Commits the duplicate removal computed from <paramref name="snapshotJson"/>. The config is
    /// shared: Claude itself and the daemon's trust write both update it, and nothing in this
    /// codebase offers a cross-process lock for it (the daemon's trust write serializes only
    /// in-process) — so kcap-side writers serialize under a named mutex keyed on the path, and the
    /// remaining window against OTHER writers is closed by re-reading INSIDE the lock immediately
    /// before committing and aborting (<see cref="CleanOutcome.Conflicted"/>, nothing written) when
    /// the file no longer matches the snapshot the findings were computed from — a blind rewrite
    /// there would silently drop their update. The write is an atomic sibling-rename that preserves
    /// the target's Unix mode (a 0600 config must not come back 0644; new files default owner-only).
    /// </summary>
    /// <param name="afterReReadForTesting">Test hook, invoked INSIDE the config lock after the
    /// snapshot re-check passes and before the write — lets a test park the commit while it
    /// proves a concurrent kcap writer blocks on the same lock. Never set in production.</param>
    internal static CleanOutcome TryCleanClaudeConfig(string claudeConfigPath, string snapshotJson,
                                                      string? nativeBinaryPath, out string? error,
                                                      Action? afterReReadForTesting = null) {
        error = null;
        try {
            // The shared cross-process lock every kcap writer of this file takes
            // (ClaudeLauncher's trust write included) — see ConfigFileLock.
            using var _ = ConfigFileLock.Acquire(claudeConfigPath);

            if (!string.Equals(File.ReadAllText(claudeConfigPath), snapshotJson, StringComparison.Ordinal))
                return CleanOutcome.Conflicted;

            afterReReadForTesting?.Invoke();

            var cleaned = McpRegistrationAudit.RemoveClaudeDuplicates(snapshotJson, nativeBinaryPath);
            WriteAtomicPreservingMode(claudeConfigPath, cleaned);
            return CleanOutcome.Cleaned;
        } catch (Exception ex) {
            error = ex.Message;
            return CleanOutcome.Failed;
        }
    }

    static void WriteAtomicPreservingMode(string path, string content) {
        var options = new FileStreamOptions {
            Mode   = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share  = FileShare.None
        };
        if (!OperatingSystem.IsWindows()) {
            UnixFileMode mode;
            try {
                mode = File.Exists(path) ? File.GetUnixFileMode(path)
                                         : UnixFileMode.UserRead | UnixFileMode.UserWrite;
            } catch {
                mode = UnixFileMode.UserRead | UnixFileMode.UserWrite; // unreadable → fail safe to owner-only
            }
            options.UnixCreateMode = mode;
        }

        var tmp = path + ".tmp-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N");
        try {
            using (var stream = new FileStream(tmp, options))
            using (var writer = new StreamWriter(stream))
                writer.Write(content);
            if (OperatingSystem.IsWindows()) {
                // File.Replace (ReplaceFile semantics) preserves the DESTINATION's ACL and
                // attributes; Move(overwrite) would publish the temp file's inherited DACL
                // over an explicitly-restricted config ACL.
                File.Replace(tmp, path, destinationBackupFileName: null);
            } else {
                File.Move(tmp, path, overwrite: true);
            }
        } catch {
            try { File.Delete(tmp); } catch { /* best-effort */ }
            throw;
        }
    }

    static async Task<int> AuditEntriesAsync(TextWriter output, string claudeConfigPath, IReadOnlyList<RegistrationFile> registrations, string? nativeBinaryPath) {
        var issues = 0;

        // Claude's own config participates in the stale scan too (top-level scope).
        foreach (var file in registrations.Append(new("Claude", claudeConfigPath, "mcpServers"))) {
            if (!File.Exists(file.Path)) continue;

            IReadOnlyList<ConfiguredKcapServer> servers;
            try { servers = file.Read(file.Path); } catch { continue; }

            foreach (var server in servers) {
                // First: no setup or update heals the path of an entry the user changed, which an old command may be.
                if (server.OldToolset is not null && file.Path != claudeConfigPath) {
                    await ReportOldCommandAsync(output, file.Label, file.Path, server);
                    issues++;
                } else if (McpRegistrationAudit.IsAbsoluteKcapBinaryPath(server.Command)
                        && await ReportStaleAsync(output, file.Label, file.Path, server.Name, server.Command, nativeBinaryPath)) {
                    issues++;
                }
            }
        }

        return issues;
    }

    static Task ReportOldCommandAsync(TextWriter output, string label, string configPath, ConfiguredKcapServer server) {
        var current = KcapMcpReplacements.ByOldName.GetValueOrDefault(server.Name, server.Name);
        var state =
            !server.Enabled                                                   ? "it is turned off"
            : Path.IsPathRooted(server.Command) && !File.Exists(server.Command) ? $"{server.Command} no longer exists"
            :                                                                     "it still works";

        return output.WriteLineAsync(
            $"  outdated MCP registration '{server.Name}' ({label}) in {configPath}: {state}, and its tools are not on today's '{current}' " +
            "server while it is there. `kcap refresh` moves them if kcap can tell the entry is its own; to move them yourself, delete the entry and run `kcap refresh`");
    }

    /// <returns>Whether there was anything to report.</returns>
    static async Task<bool> ReportStaleAsync(TextWriter output, string label, string configPath,
                                            string name, string command, string? nativeBinaryPath) {
        if (!File.Exists(command)) {
            await output.WriteLineAsync(
                $"  stale MCP registration '{name}' ({label}) in {configPath}: {command} no longer exists — re-run `kcap setup`");
            return true;
        }

        if (nativeBinaryPath is not null &&
            !string.Equals(command, nativeBinaryPath, StringComparison.Ordinal)) {
            await output.WriteLineAsync(
                $"  outdated MCP registration '{name}' ({label}) in {configPath}: points at {command}, " +
                $"current binary is {nativeBinaryPath} (healed by the next `kcap setup` or `kcap update`)");
            return true;
        }

        return false;
    }
}
