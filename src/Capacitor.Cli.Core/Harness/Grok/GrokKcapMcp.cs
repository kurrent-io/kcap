using System.Text.Json;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Toml;
using Tomlyn.Model;

namespace Capacitor.Cli.Core.Harness.Grok;

/// <summary>Restores only names a prerelease recorded as its own in the disabled-server ledger.</summary>
public static class GrokKcapMcp {
    const string DisabledKey = "disabled_mcp_servers";
    const string LedgerFileName = "kcap-disabled-mcp-v1.json";

    public static bool HasLedger(GrokPaths paths) => File.Exists(Path.Combine(paths.Home, LedgerFileName));

    public static TomlConfigFile.Outcome Restore(GrokPaths paths) {
        var ledgerPath = Path.Combine(paths.Home, LedgerFileName);
        if (!File.Exists(ledgerPath)) return TomlConfigFile.Outcome.Unchanged;

        try {
            if (JsonNode.Parse(File.ReadAllText(ledgerPath)) is not JsonArray names
                || names.Any(n => n is not JsonValue value || !value.TryGetValue<string>(out _)))
                return TomlConfigFile.Outcome.Failed;
            var owned = names.Select(n => n!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);

            var outcome = File.Exists(paths.ConfigToml)
                ? TomlConfigFile.Edit(paths.ConfigToml, root => RestoreNames(root, owned))
                : TomlConfigFile.Outcome.Unchanged;
            if (outcome != TomlConfigFile.Outcome.Failed) File.Delete(ledgerPath);
            return outcome;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) {
            return TomlConfigFile.Outcome.Failed;
        }
    }

    static bool RestoreNames(TomlTable root, IReadOnlySet<string> owned) {
        if (!root.TryGetValue(DisabledKey, out var value)) return false;
        if (value is not TomlArray disabled || disabled.Any(n => n is not string))
            throw new FormatException("Expected a disabled MCP server list.");

        var kept = disabled.Cast<string>().Where(n => !owned.Contains(n)).ToList();
        if (kept.Count == disabled.Count) return false;
        if (kept.Count == 0) root.Remove(DisabledKey);
        else root[DisabledKey] = TomlConfigFile.StringArray(kept);
        return true;
    }
}
