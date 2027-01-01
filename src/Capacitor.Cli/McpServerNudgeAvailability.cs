using System.Text;
using System.Text.Json.Nodes;
using Capacitor.Cli.Commands;
using Capacitor.Cli.Core.Harness;
using Capacitor.Cli.Core.Harness.Antigravity;
using Capacitor.Cli.Core.Harness.Claude;
using Capacitor.Cli.Core.Harness.Codex;
using Capacitor.Cli.Core.Harness.Copilot;
using Capacitor.Cli.Core.Harness.Cursor;
using Capacitor.Cli.Core.Harness.Gemini;
using Capacitor.Cli.Core.Harness.Kiro;
using Capacitor.Cli.Core.Harness.Muse;
using Capacitor.Cli.Core.Harness.OpenCode;
using Capacitor.Cli.Core.Harness.Pi;
using Capacitor.Cli.Core.Mcp;

namespace Capacitor.Cli;

/// <summary>
/// Is a kcap MCP server actually MATERIALIZED in the invoking harness's on-disk config? A
/// SessionStart nudge tells the agent to use tools that exist only if that server is registered, so
/// a stale install (an upgraded CLI whose harness config predates the server) must not be nudged
/// toward a tool it lacks.
///
/// <para>This reads the real config entry — not an ownership marker — so it also catches a
/// manually-removed, disabled, or malformed entry. It is a CONFIG-LEVEL check, deliberately NOT a
/// runtime health probe (we never spawn/handshake the server at hook time). The one residual — a
/// materialized entry whose server nonetheless fails to launch — yields at worst a benign
/// tool-not-found, repaired by <c>kcap setup</c>/<c>kcap doctor</c>.</para>
///
/// <para>Fails CLOSED: any absent / disabled / malformed / unreadable config suppresses the nudge.</para>
/// </summary>
static class McpServerNudgeAvailability {
    /// <summary>Whether an enabled server of the harness has the toolset's tools. The command an entry runs decides; its name
    /// does only where the command does not show which server it runs.</summary>
    /// <param name="toolset">One of <see cref="KcapMcpToolsets.Names"/>.</param>
    /// <param name="codexConfigPath">Overrides the Codex <c>config.toml</c> path (test seam); null uses the default.</param>
    /// <param name="audience">The session asking; null is an interactive session.</param>
    public static bool IsRegisteredFor(HarnessId harness, HarnessRegistry harnesses, string toolset,
                                       string? codexConfigPath = null, SessionStartAudience? audience = null) {
        // The on-disk config is machine-wide. A flow participant is launched with only its flow's
        // servers (a strict MCP config, disabled inheritance or an isolated home), so it has none of these.
        if (audience?.IsFlowParticipant is true) return false;

        try {
            return harness switch {
                // Claude loads the plugin's bundled .mcp.json, so the server is available exactly when
                // the plugin is effectively installed AND the copy Claude loads names it.
                HarnessId.Claude  => ClaudePluginInstaller.EffectiveMcpJsonPath(harnesses.Of<ClaudeHarness>().Paths.UserSettings) is { } mcpJson
                                  && JsonBlockServes(mcpJson, "mcpServers", toolset),
                HarnessId.Codex   => CodexConfigToml.ReadEnabledMcpServerCommandLines(codexConfigPath ?? harnesses.Of<CodexHarness>().Paths.ConfigToml)
                                        .Any(s => Serves(s.Name, s.CommandLine, toolset)),
                HarnessId.Cursor  => JsonBlockServes(harnesses.Of<CursorHarness>().Paths.UserMcpJson, "mcpServers", toolset),
                HarnessId.Copilot => JsonBlockServes(harnesses.Of<CopilotHarness>().Paths.McpConfigJson, "mcpServers", toolset),
                HarnessId.Gemini  => JsonBlockServes(harnesses.Of<GeminiHarness>().Paths.SettingsJson, "mcpServers", toolset),
                HarnessId.Kiro    => JsonBlockServes(harnesses.Of<KiroHarness>().Paths.SettingsMcpJson, "mcpServers", toolset),
                // OpenCode's block key is `mcp`, not `mcpServers`.
                HarnessId.OpenCode    => JsonBlockServes(harnesses.Of<OpenCodeHarness>().Paths.McpConfigJson, "mcp", toolset),
                HarnessId.Antigravity => JsonBlockServes(harnesses.Of<AntigravityHarness>().Paths.McpConfigJson, "mcpServers", toolset),
                // The Pi bridge lists the toolsets it runs, as `kcap mcp <toolset>`.
                HarnessId.Pi          => PiHas(harnesses, toolset),
                HarnessId.Muse        => MuseHas(harnesses.Of<MuseHarness>().Paths.SettingsJson, toolset),
                _ => false
            };
        } catch {
            return false; // fail closed
        }
    }

    static bool Serves(string name, IReadOnlyList<string> commandLine, string toolset) {
        string[] args = [.. commandLine.Skip(1).SkipWhile(a => a != "mcp")];

        var goesByName = name.Equals($"kcap-{toolset}", StringComparison.OrdinalIgnoreCase);

        // A wrapper script, a whole command in one string, or a url.
        if (args.Length == 0) return goesByName;

        var isKcap = KcapBinaryCommand.IsKcap(commandLine[0]);
        if (!isKcap && !KcapMcpServers.HasToolsets(name.ToLowerInvariant())) return false;

        args = args[1..];

        return args switch {
            [['-', ..], ..]    => McpToolsetOptions.Parse(args, out _) is { } options && options.Toolsets.Contains(toolset)
                               && (!options.ReadOnly || McpToolsetTools.ByToolset[toolset].All(t => t.Annotations.ReadOnlyHint is true)),
            [var alone, .. var rest] when alone is "artefacts" || KcapMcpToolsets.Names.Contains(alone) =>
                (alone is "artefacts" ? "pages" : alone) == toolset && McpToolsetOptions.MisplacedIn(rest) is null,
            // Another program's own `mcp`, such as `uvx mcp run …`.
            _                  => !isKcap && goesByName,
        };
    }

    static bool PiHas(HarnessRegistry harnesses, string token) {
        try {
            var path = harnesses.Of<PiHarness>().Paths.KcapMcpExtension;
            if (!File.Exists(path)) return false;
            // Strip JS comments FIRST so a commented-out `KCAP_MCP_SERVERS = [...]` before the real
            // declaration can't be matched, then find the real `KCAP_MCP_SERVERS = [ … ]` array and
            // require the token as an exact array ELEMENT — not a substring, so a token inside an
            // unrelated string doesn't count either.
            var content = StripJsComments(File.ReadAllText(path));
            for (var k = content.IndexOf("KCAP_MCP_SERVERS", StringComparison.Ordinal);
                 k >= 0;
                 k = content.IndexOf("KCAP_MCP_SERVERS", k + 1, StringComparison.Ordinal)) {
                var eq = content.IndexOf('=', k);
                if (eq < 0) continue;
                var open = content.IndexOf('[', eq);
                if (open < 0) continue;
                var close = content.IndexOf(']', open);
                if (close < 0) return false;
                var elements = content.Substring(open + 1, close - open - 1)
                    .Split(',')
                    .Select(e => e.Trim());
                return elements.Any(e => e == $"\"{token}\"" || e == $"'{token}'");
            }
            return false;
        } catch {
            return false;
        }
    }

    /// <summary>Removes JS line (<c>//…</c>) and block (<c>/* … */</c>) comments so a commented-out
    /// server list can't be mistaken for the real declaration. Not string-literal-aware, which is
    /// safe here: the generated extension carries no <c>//</c> or <c>/*</c> inside the single-line
    /// string literals near the declaration.</summary>
    static string StripJsComments(string s) {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++) {
            if (i + 1 < s.Length && s[i] == '/' && s[i + 1] == '/') {
                i += 2;
                while (i < s.Length && s[i] != '\n') i++;
                if (i < s.Length) sb.Append('\n'); // keep the newline
            } else if (i + 1 < s.Length && s[i] == '/' && s[i + 1] == '*') {
                i += 2;
                while (i + 1 < s.Length && !(s[i] == '*' && s[i + 1] == '/')) i++;
                i++; // land on the '/' of '*/'; the loop's i++ steps past it
            } else {
                sb.Append(s[i]);
            }
        }
        return sb.ToString();
    }

    /// <summary>Muse reads `mcpServers` or `mcp_servers`, and loads no server at all from a file holding both.</summary>
    static bool MuseHas(string path, string toolset) {
        if (!File.Exists(path) || JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root) return false;

        return (root.ContainsKey("mcpServers"), root.ContainsKey("mcp_servers")) switch {
            (true, false) => BlockServes(root, "mcpServers", toolset),
            (false, true) => BlockServes(root, "mcp_servers", toolset),
            _             => false
        };
    }

    static bool JsonBlockServes(string path, string blockKey, string toolset) =>
        File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject root && BlockServes(root, blockKey, toolset);

    static bool BlockServes(JsonObject root, string blockKey, string toolset) =>
        root[blockKey] is JsonObject block && block.Any(e => EntryServes(e.Key, e.Value, toolset));

    static bool EntryServes(string name, JsonNode? node, string toolset) {
        try {
            return node is JsonObject entry && IsEnabled(entry) && CommandLine(entry) is { } line && Serves(name, line, toolset);
        } catch (ArgumentException) {
            return false; // a key given twice, which the parser reports only once the entry is read
        }
    }

    /// <summary>Honors the harness's own switch STRICTLY: OpenCode's <c>enabled</c> counts only as a Boolean true, Kiro's
    /// <c>disabled</c> only as a Boolean false; a non-Boolean or any other shape suppresses. An absent switch means enabled.</summary>
    static bool IsEnabled(JsonObject entry) =>
        (!entry.TryGetPropertyValue("enabled", out var enabled) || enabled is JsonValue e && e.TryGetValue<bool>(out var on) && on)
     && (!entry.TryGetPropertyValue("disabled", out var disabled) || disabled is JsonValue d && d.TryGetValue<bool>(out var off) && !off);

    /// <summary>The command and its arguments, which OpenCode keeps in one array. The command is empty when the entry has
    /// none. Null when any of it is malformed.</summary>
    static IReadOnlyList<string>? CommandLine(JsonObject entry) {
        IEnumerable<JsonNode?>? nodes = (entry["command"], entry["args"]) switch {
            (JsonArray whole, _)          => whole,
            (var command, null)           => [command ?? ""],
            (var command, JsonArray args) => args.Prepend(command ?? ""),
            _                             => null,
        };
        if (nodes is null) return null;

        var parts = new List<string>();

        foreach (var node in nodes) {
            if (node is not JsonValue value || !value.TryGetValue(out string? part)) return null;
            parts.Add(part);
        }

        return parts;
    }
}
