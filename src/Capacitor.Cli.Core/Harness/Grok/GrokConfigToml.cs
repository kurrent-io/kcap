using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Capacitor.Cli.Core.Mcp;
using Capacitor.Cli.Core.Toml;
using Tomlyn.Model;

namespace Capacitor.Cli.Core.Harness.Grok;

public static class GrokConfigToml {
    const string ServersKey = "mcp_servers";
    const string OwnerKey = "KCAP_GROK_MCP_REGISTRATION";

    static readonly IReadOnlyList<KcapMcpServer> Servers = KcapMcpServers.ForHarness("grok");

    public static TomlConfigFile.Outcome RegisterKcapMcpServers(GrokPaths paths, Func<string?>? resolveBinaryPath = null) {
        var command = KcapBinaryCommand.Resolve(resolveBinaryPath);
        var result = TomlConfigFile.Edit(paths.ConfigToml, root => {
            if (root.TryGetValue(ServersKey, out var value) && value is not TomlTable)
                throw new FormatException("Expected a Grok MCP server table.");

            var servers = TomlConfigFile.GetOrAddTable(root, ServersKey);
            var changed = false;
            foreach (var server in Servers) {
                var timeout = TimeoutSeconds(server);
                var marker = Fingerprint(command, server.Args, timeout);
                if (servers.TryGetValue(server.Name, out var existing)
                    && (OwnedMarker(existing, server) is not { } owned || owned == marker))
                    continue;

                var entry = new TomlTable {
                    ["command"] = command,
                    ["args"] = TomlConfigFile.StringArray(server.Args),
                    ["env"] = new TomlTable { [OwnerKey] = marker },
                };
                if (timeout is { } seconds) entry["tool_timeout_sec"] = seconds;
                servers[server.Name] = entry;
                changed = true;
            }
            return changed;
        });
        if (result == TomlConfigFile.Outcome.Failed) return result;

        var restored = GrokKcapMcp.Restore(paths);
        return restored == TomlConfigFile.Outcome.Unchanged ? result : restored;
    }

    public static bool OwnsAnything(GrokPaths paths) =>
        TomlConfigFile.Read(paths.ConfigToml) is { } root
        && root.TryGetValue(ServersKey, out var value) && value is TomlTable servers
        && Servers.Any(server => servers.TryGetValue(server.Name, out var entry) && OwnedMarker(entry, server) is not null);

    public static bool HasEnabledKcapMcpServers(GrokPaths paths) {
        if (TomlConfigFile.Read(paths.ConfigToml) is not { } root
            || !root.TryGetValue(ServersKey, out var value) || value is not TomlTable servers) return false;

        var disabled = root.TryGetValue("disabled_mcp_servers", out var names) ? names as TomlArray : null;
        return Servers.All(server => disabled?.Contains(server.Name) != true
            && servers.TryGetValue(server.Name, out var entry) && entry is TomlTable table
            && (!table.TryGetValue("enabled", out var enabled) || enabled is true)
            && table.TryGetValue("command", out var command) && command is string exe && KcapBinaryCommand.IsKcap(exe)
            && table.TryGetValue("args", out var args) && args is TomlArray array && array.SequenceEqual(server.Args));
    }

    public static TomlConfigFile.Outcome UnregisterKcapMcpServers(GrokPaths paths) {
        if (!File.Exists(paths.ConfigToml)) return TomlConfigFile.Outcome.Unchanged;

        return TomlConfigFile.Edit(paths.ConfigToml, root => {
            if (!root.TryGetValue(ServersKey, out var value) || value is not TomlTable servers) return false;
            var changed = false;
            foreach (var server in Servers) {
                if (servers.TryGetValue(server.Name, out var entry) && OwnedMarker(entry, server) is not null)
                    changed |= servers.Remove(server.Name);
            }
            if (changed && servers.Count == 0) root.Remove(ServersKey);
            return changed;
        });
    }

    static string? OwnedMarker(object? value, KcapMcpServer server) {
        if (value is not TomlTable table
            || !table.TryGetValue("env", out var environment) || environment is not TomlTable { Count: 1 } env
            || !env.TryGetValue(OwnerKey, out var owner) || owner is not string marker
            || !table.TryGetValue("command", out var command) || command is not string exe || !KcapBinaryCommand.IsKcap(exe)
            || !table.TryGetValue("args", out var args) || args is not TomlArray array || array.Any(arg => arg is not string))
            return null;

        var hasTimeout = table.TryGetValue("tool_timeout_sec", out var timeout);
        if (table.Count != (hasTimeout ? 4 : 3) || (hasTimeout && timeout is not long)) return null;
        var seconds = (long?)timeout;
        if (marker == Fingerprint(exe, array.Cast<string>(), seconds)) return marker;

        return marker == "1" && seconds == TimeoutSeconds(server) && array.SequenceEqual(server.Args) ? marker : null;
    }

    static long? TimeoutSeconds(KcapMcpServer server) =>
        server.ToolTimeout is { } timeout ? (long)timeout.TotalSeconds : null;

    // Compare the installed entry with its original values even after the canonical registration changes.
    static string Fingerprint(string command, IEnumerable<string> args, long? timeout) {
        var argv = new JsonArray(args.Select(arg => (JsonNode?)JsonValue.Create(arg)).ToArray());
        var entry = new JsonArray(JsonValue.Create(command), argv, JsonValue.Create(timeout));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entry.ToJsonString())));
    }
}
