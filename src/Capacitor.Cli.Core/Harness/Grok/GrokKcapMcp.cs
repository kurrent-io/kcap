using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Mcp;
using Capacitor.Cli.Core.Skills;
using Capacitor.Cli.Core.Toml;
using Tomlyn.Model;

namespace Capacitor.Cli.Core.Harness.Grok;

/// <summary>
/// Keeps kcap's MCP servers out of Grok, which imports them from Cursor's config: Grok's first turn
/// stalls once it starts eight or more stdio servers, and kcap alone registers more than that. The
/// servers are named in <c>disabled_mcp_servers</c> in Grok's <c>config.toml</c>, which Grok applies to
/// imported servers too, and the names kcap added are recorded beside it so removal takes back only those.
///
/// <para>A list that already names a kcap server kcap did not add is the user's own selection and is
/// left as it is.</para>
/// </summary>
public static class GrokKcapMcp {
    const string DisabledKey    = "disabled_mcp_servers";
    const string LedgerFileName = "kcap-disabled-mcp-v1.json";

    static IReadOnlyList<string> KcapNames => [.. KcapMcpServers.All.Select(s => s.Name)];

    public static TomlConfigFile.Outcome Disable(GrokPaths paths) {
        // Without the ledger kcap cannot tell its own names from the user's, so it changes nothing.
        if (ReadLedger(paths) is not { } ledger) return TomlConfigFile.Outcome.Failed;
        var added = new List<string>();

        var outcome = TomlConfigFile.Edit(paths.ConfigToml, root => {
            if (DisabledList(root) is not { } disabled) return false;

            added.AddRange(NamesToDisable(disabled, ledger, KcapNames));
            foreach (var name in added) disabled.Add(name);

            root[DisabledKey] = TomlConfigFile.StringArray(disabled);
            return added.Count > 0;
        });

        if (outcome != TomlConfigFile.Outcome.Updated || TryWriteLedger(paths, [.. ledger, .. added])) return outcome;

        // Names left unrecorded would read as the user's own selection and never come back on.
        TomlConfigFile.Edit(paths.ConfigToml, root => Without(root, added.ToHashSet()));
        return TomlConfigFile.Outcome.Failed;
    }

    public static TomlConfigFile.Outcome Restore(GrokPaths paths) {
        if (ReadLedger(paths) is not { } ledger) return TomlConfigFile.Outcome.Failed;
        if (ledger.Count == 0) return TomlConfigFile.Outcome.Unchanged;

        var outcome = File.Exists(paths.ConfigToml)
            ? TomlConfigFile.Edit(paths.ConfigToml, root => Without(root, ledger))
            : TomlConfigFile.Outcome.Unchanged;

        if (outcome == TomlConfigFile.Outcome.Failed) return outcome;

        try {
            File.Delete(LedgerPath(paths));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return TomlConfigFile.Outcome.Failed;
        }

        return outcome;
    }

    /// <summary>Drops <paramref name="names"/> from the list, and the key with them once it is empty.</summary>
    static bool Without(TomlTable root, IReadOnlySet<string> names) {
        if (DisabledList(root) is not { } disabled) return false;

        var kept = disabled.Where(n => !names.Contains(n)).ToList();
        if (kept.Count == disabled.Count) return false;

        if (kept.Count == 0) root.Remove(DisabledKey);
        else root[DisabledKey] = TomlConfigFile.StringArray(kept);

        return true;
    }

    /// <summary>The kcap servers to add: none when the list already names one kcap did not add, else every
    /// one neither listed nor added before, so a server the user enabled again stays enabled.</summary>
    internal static IReadOnlyList<string> NamesToDisable(
            IReadOnlyCollection<string> disabled, IReadOnlySet<string> ledger, IReadOnlyList<string> kcapNames) {
        if (kcapNames.Any(n => disabled.Contains(n) && !ledger.Contains(n))) return [];

        return [.. kcapNames.Where(n => !ledger.Contains(n) && !disabled.Contains(n))];
    }

    /// <summary>The list's names, empty when the key is absent, or null for a shape kcap does not overwrite.</summary>
    static List<string>? DisabledList(TomlTable root) =>
        !root.TryGetValue(DisabledKey, out var value) ? []
      : value is TomlArray array && array.All(v => v is string) ? [.. array.Cast<string>()]
      : null;

    static string LedgerPath(GrokPaths paths) => Path.Combine(paths.Home, LedgerFileName);

    /// <summary>The names kcap added, empty when there is no ledger, or null when it cannot be read.</summary>
    static HashSet<string>? ReadLedger(GrokPaths paths) {
        try {
            var path = LedgerPath(paths);
            if (!File.Exists(path)) return [];
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonArray names) return null;

            return [.. names.Select(n => n is JsonValue v && v.TryGetValue<string>(out var name) ? name : null).OfType<string>()];
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
            return null;
        }
    }

    static bool TryWriteLedger(GrokPaths paths, IEnumerable<string> names) {
        var array = new JsonArray();
        foreach (var name in names.Order(StringComparer.Ordinal)) array.Add((JsonNode)JsonValue.Create(name));

        try {
            AtomicFile.Replace(LedgerPath(paths), array.ToJsonString());
            return true;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return false;
        }
    }
}
